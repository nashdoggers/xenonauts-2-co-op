using System;
using System.Diagnostics;
using FlyingWormConsole3.LiteNetLib;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;

namespace X2Coop.Session
{
    /// <summary>
    /// Guest side of the session handshake (spec section 6): on transport
    /// Connected it sends Hello (SessionHello.Collect fills versions, commits,
    /// player name, pack stamps), then waits for HelloAck.
    ///
    ///   accept -> Runner already adopted the assigned session id (envelope);
    ///             logs "HelloAck accept". T3.3's SaveReceiver takes over next.
    ///   reject -> logs "join rejected: <host's human-readable Detail>" and
    ///             stays CONNECTED - the host does not kick, so a later retry
    ///             (x2coop.joinRetryMs cadence, or the T2.4 Join button calling
    ///             SendHello again) can succeed after e.g. the host reaches the
    ///             Strategy screen. Retry is OFF by default (joinRetryMs=0).
    ///   timeout -> AwaitingAck for longer than x2coop.ackTimeoutMs (default
    ///             10 s, T2.5) drops back to Idle so a stuck "joining" can
    ///             never wedge the UI - Hello is then re-drivable.
    ///   HostEnded -> the host closed the session: log, drop to Idle and
    ///             disconnect the peer gracefully (no 30 s timeout wait).
    ///   disconnect -> back to Idle; a fresh Connect restarts the handshake.
    ///
    /// T3.6 additions:
    ///   - <see cref="RequestResync"/>: the single guest -> host resync
    ///     request path (Resync button, HostReturned relay, periodic
    ///     x2coop.resyncMinutes timer, deferred mid-stream resync).
    ///   - HostLeftStrategy/HostReturned drive _hostBusy (pauses the timer)
    ///     and the on-return auto-resync.
    ///   - <see cref="NotifyMirrorLost"/>: the guest's ACTIVE mirror world
    ///     died mid-session -> SessionNotice{GuestMirrorLost} to the host.
    /// </summary>
    public static class SessionClient
    {
        private enum State : byte { Idle = 0, AwaitingAck = 1, InSession = 2, Rejected = 3 }

        private static Runner _runner;
        private static State _state = State.Idle;
        private static readonly Stopwatch _retryWatch = new Stopwatch();
        private static readonly Stopwatch _ackWatch = new Stopwatch(); // AwaitingAck timeout (T2.5)
        // T3.6 resync plumbing: _resyncWatch paces the periodic
        // x2coop.resyncMinutes timer (restarts on every mirror ACTIVATION so
        // spacing is between mirrors, not wall clock); _hostBusy pauses it
        // while the host is off-strategy; _resyncOnActivate defers a
        // HostReturned-triggered resync while a stream is already in flight;
        // _lastMode detects the ->Active transition.
        // T3.6-r1 (review I1) single-flight + debounce: _resyncOutstanding
        // latches from a ResyncReq send until the answering SaveOffer lands
        // (or HostReturned/disconnect/stale-timeout clears it) - a second
        // trigger MERGES into the in-flight stream instead of re-queuing the
        // host (each re-queue restarts SaveStreamer's _pendingTimer and
        // starves the offer) and resetting our receive buffer.
        // _resyncReqWatch doubles as the post-completion debounce
        // (x2coop.resyncReqMinMs) and the stale-outstanding timeout clock;
        // _resyncOnReturn holds a request made while the host was off-strategy
        // until HostReturned collapses it into the single auto-resync.
        private static readonly Stopwatch _resyncWatch = new Stopwatch();
        private static bool _hostBusy;
        private static bool _hostAway; // off its map, also while we watch its battle: then nothing brings the map back but HostReturned
        private static bool _resyncOnActivate;
        private static bool _resyncOnReturn;
        private static bool _resyncOutstanding;
        private static readonly Stopwatch _resyncReqWatch = new Stopwatch();
        private static MirrorMode _lastMode = MirrorMode.Off;
        private const int DefaultResyncReqMinMs = 1500;   // debounce completed resyncs
        private const int DefaultResyncReqStaleMs = 30000; // offerReadyTimeoutMs(15s) + slack

        private const int NoSaveMs = 75000;
        private static readonly Stopwatch _noSaveWatch = new Stopwatch();

        /// <summary>Accepted, but the save never came (the host gave the transfer up): ask again.</summary>
        private static void TickNoSave()
        {
            if (_state != State.InSession || MirrorState.Mode != MirrorMode.Off || _hostBusy)
            {
                _noSaveWatch.Reset();
                return;
            }
            if (!_noSaveWatch.IsRunning) { _noSaveWatch.Restart(); return; }
            if (_noSaveWatch.ElapsedMilliseconds < NoSaveMs) { return; }
            _noSaveWatch.Restart();
            RequestResync(ResyncReason.SaveLoadFailed, "no save after " + NoSaveMs / 1000 + " s");
        }

        /// <summary>Guest lifecycle for the T2.4 panel / tests.</summary>
        public static string Status
        {
            get
            {
                switch (_state)
                {
                    case State.AwaitingAck: return "joining";
                    case State.InSession: return "in-session";
                    case State.Rejected: return "rejected";
                    default: return "idle";
                }
            }
        }

        /// <summary>Subscribe to a Runner's event streams (idempotent per runner).</summary>
        public static void Attach(Runner runner)
        {
            if (runner == null || ReferenceEquals(_runner, runner)) { return; }
            Detach();
            _runner = runner;
            _runner.MessageDecoded += OnMessage;
            _runner.NetEventReceived += OnNetEvent;
            Log.Info("session client attached");
        }

        public static void Detach()
        {
            Runner r = _runner;
            if (r == null) { return; }
            try { r.MessageDecoded -= OnMessage; } catch { }
            try { r.NetEventReceived -= OnNetEvent; } catch { }
            _runner = null;
            EndSessionToIdle();
            Log.Info("session client detached");
        }

        /// <summary>
        /// Session-end reset shared by every leave path: remote disconnect,
        /// HostEnded notice, and the Tick-level transport-stop backstop.
        /// Drops join/resync state and runs SaveReceiver.Reset - which is
        /// what releases MirrorMode, the guest save dir, firewall/pick-gate
        /// counters, DeltaSink watermarks and the whole T5.3 applier state.
        /// </summary>
        /// <param name="rejoining">
        /// Rejoin will try again: an established mirror stays on screen, frozen and read-only.
        /// </param>
        private static void EndSessionToIdle(bool rejoining = false)
        {
            bool wasInSession = _state == State.InSession;
            _state = State.Idle;
            _retryWatch.Reset();
            _ackWatch.Reset();
            _resyncWatch.Reset();
            _hostBusy = _hostAway = false;
            _resyncOnActivate = false;
            _resyncOnReturn = false;
            _resyncOutstanding = false;
            _saveRefused = false;
            _resyncReqWatch.Reset();
            // Lists of a connection that is gone. After a rejoin the host sends them anew; until then nothing can be ordered.
            Research.ResearchLink.Reset();
            Battle.BattleRequests.Reset();
            if (rejoining)
            {
                if (wasInSession)
                {
                    SaveReceiver.HoldForRejoin();
                    _lastMode = MirrorState.Mode;
                }
                return;
            }
            Rejoin.Stop("session over");
            _lastMode = MirrorMode.Off;
            SaveReceiver.Reset();
        }

        private static void OnNetEvent(NetTransport.NetEvent evt)
        {
            try
            {
                NetTransport t = _runner != null ? _runner.Transport : null;
                if (t == null || t.CurrentRole != NetTransport.Role.Guest) { return; }

                if (evt.Kind == NetTransport.NetEventKind.Connected)
                {
                    Log.Info("session guest: connected peer=" + evt.PeerId + ", sending hello");
                    SendHello();
                }
                else if (evt.Kind == NetTransport.NetEventKind.Disconnected)
                {
                    if (t.ServerPeerId >= 0) { return; } // an older dial ended; Join has started a new one since
                    if (_state == State.InSession)
                    {
                        Log.Info("session guest: disconnected from host (" + (evt.Reason ?? "?") + ")");
                        GuestExit.NoteReason(ExitReason.Lost);
                    }
                    else if (_state != State.Idle)
                    {
                        Log.Info("session guest: connect/handshake ended (" + (evt.Reason ?? "?") + ")");
                    }
                    EndSessionToIdle(Rejoin.OnLost(_state == State.InSession, evt.Reason));
                }
            }
            catch (Exception ex)
            {
                Log.Exception("session guest net-event", ex);
            }
        }

        private static void OnMessage(int peerId, NetMessage msg)
        {
            try
            {
                NetTransport t = _runner != null ? _runner.Transport : null;
                if (t == null || t.CurrentRole != NetTransport.Role.Guest) { return; }
                SessionNoticeMsg notice = msg as SessionNoticeMsg;
                if (notice != null)
                {
                    if (notice.Notice == SessionNoticeKind.HostEnded)
                    {
                        // The host closed the session: stop waiting/retrying and
                        // drop the link gracefully - the transport teardown lands
                        // right behind the notice on the host side anyway, and
                        // the panel's HostEnded banner survives the disconnect.
                        Log.Info("session guest: HostEnded - host closed the session");
                        if (t.ServerPeerId >= 0)
                        {
                            t.Disconnect(t.ServerPeerId);
                        }
                        if (_state == State.InSession) { GuestExit.NoteReason(ExitReason.HostEnded); }
                        EndSessionToIdle();
                    }
                    else if (notice.Notice == SessionNoticeKind.HostLeftStrategy)
                    {
                        // Host went to battle/menu: pause the periodic resync
                        // clock (a resync mid-absence would stream a stale
                        // snapshot anyway).
                        _hostBusy = _hostAway = true;
                        // What the host sends next belongs to another world.
                        Replication.StateApplier.NoteHostLeft();
                        if (_resyncOutstanding)
                        {
                            // The host left before it answered: ask again when it is back.
                            _resyncOutstanding = false;
                            _resyncOnReturn = true;
                            UI.CoopPanel.NoteResyncDropped();
                        }
                        // Joined, or came back, while the host is in a battle: if it ends before its copy got here, ask for the map.
                        else if (_state == State.InSession
                            && (MirrorState.Mode == MirrorMode.Off || (MirrorState.Mode == MirrorMode.Detached && Rejoin.Busy))) { _resyncOnReturn = true; }
                    }
                    else if (notice.Notice == SessionNoticeKind.HostReturned)
                    {
                        _hostBusy = _hostAway = false;
                        // Any request sent before the departure is stale by
                        // definition - the host-side pending offer either
                        // already streamed (answered) or timed out while the
                        // world was gone. Clear so exactly one fresh request
                        // goes out below, not held back as too soon after it.
                        _resyncOutstanding = false;
                        _resyncReqWatch.Reset();
                        if (_state == State.InSession)
                        {
                            MirrorMode mode = MirrorState.Mode;
                            bool wantResync = _resyncOnReturn;
                            _resyncOnReturn = false;
                            if (mode == MirrorMode.Receiving || mode == MirrorMode.PendingActivate)
                            {
                                // A stream is already in flight, but it was
                                // serialized BEFORE the host returned - its
                                // baseline is stale. Re-sync once it activates
                                // instead of mirroring a pre-return snapshot.
                                _resyncOnActivate = true;
                                Log.Info("session guest: HostReturned mid-stream"
                                    + " - resync deferred to activation");
                            }
                            else if (mode == MirrorMode.Active || wantResync)
                            {
                                // Active: our mirror's snapshot predates the
                                // host's battle/menu round-trip - stale by
                                // definition. wantResync (incl. Detached):
                                // the user asked for a resync while the host
                                // was busy - fire it now that the world is
                                // back instead of stacking a second request
                                // on top of it.
                                RequestResync(ResyncReason.HostRequested,
                                    wantResync && mode != MirrorMode.Active
                                        ? "host returned (deferred request)"
                                        : "host returned to strategy");
                            }
                            // Detached/Off with no pending request: the guest
                            // left the mirror (or never loaded it) - nothing is
                            // asked for here. Reload map brings it back, and so
                            // does the copy the host sends of its next battle.
                        }
                    }
                    // Resynced is purely informational: the banner was already
                    // cleared at activation; Runner's "net notice" log is the
                    // <=10 s manual-resync evidence.
                    return;
                }
                // T3.3: save-stream traffic -> SaveReceiver reassembly +
                // sha verify + write + LoadGame (MirrorMode lifecycle there).
                if (msg is SaveOfferMsg offer)
                {
                    // The host answered our ResyncReq - the single-flight
                    // latch drops here (the stream itself is guarded by
                    // Mode==Receiving/PendingActivate until activation).
                    _resyncOutstanding = false;
                    _saveRefused = false;
                    PopupLink.NoteNewSave();
                    SaveReceiver.OnSaveOffer(_runner, offer);
                    return;
                }
                if (msg is SaveChunkMsg chunk)
                {
                    SaveReceiver.OnSaveChunk(_runner, chunk);
                    return;
                }
                // T5.2: host replication streams -> DeltaSink accounting
                // (T5.3 decodes+applies). Reliable StateDelta seq gaps and
                // latest-state PosDelta drops are counted/logged there.
                if (msg is StateDeltaMsg delta)
                {
                    Replication.DeltaSink.OnDelta(delta);
                    return;
                }
                if (msg is PosDeltaMsg posDelta)
                {
                    Replication.DeltaSink.OnPosDelta(posDelta);
                    return;
                }
                // T5.5: the host's world-hash request - answered at exactly the
                // requested applied seq once StateApplier's drain reaches it.
                if (msg is ResearchViewMsg view) { Research.ResearchLink.OnView(view); return; }
                if (msg is ResearchReceiptMsg receipt) { Research.ResearchLink.OnReceipt(receipt); return; }
                if (msg is DriftCheckMsg dcheck) { Replication.DriftWatch.OnCheck(_runner, dcheck); return; }
                if (msg is DriftStatusMsg dstat) { Replication.DriftWatch.OnStatus(dstat); return; }
                if (msg is Reports.ReportReceiptMsg noted) { Reports.ReportLink.OnReceipt(noted); return; }
                if (msg is EngineeringViewMsg workshops) { Orders.EngineeringLink.OnView(workshops); return; }
                if (msg is EngineeringReceiptMsg answer) { Orders.EngineeringLink.OnReceipt(answer); return; }
                if (msg is BuildViewMsg buildView) { Orders.BuildLink.OnView(buildView); return; }
                if (msg is BuildReceiptMsg buildReceipt) { Orders.BuildLink.OnReceipt(buildReceipt); return; }
                if (msg is BuildCellsMsg buildCells) { Orders.BuildLink.OnCells(buildCells); return; }
                if (msg is BattleCuesMsg cues) { Battle.BattleCues.OnCues(cues); return; }
                if (msg is BattleBlastsMsg blasts) { Battle.BattleBlasts.OnBlasts(blasts); return; }
                if (msg is BattleTalkMsg talk) { Battle.BattleTalk.OnTalk(talk); return; }
                if (msg is BattleGoalsMsg goals) { Battle.BattleGoals.OnGoals(goals); return; }
                if (msg is BattleSquadMsg squad) { Battle.BattleRequests.OnSquad(squad); return; }
                if (msg is BattleResultMsg result) { Battle.BattleRequests.OnResult(result); return; }
                if (msg is AirCombatStatusMsg air) { AirWatch.AirCombatLink.OnStatus(air, UnityEngine.Time.realtimeSinceStartup); return; }
                if (msg is AirCombatFrameMsg frame) { AirWatch.AirCombatLink.OnFrame(frame, UnityEngine.Time.realtimeSinceStartup); return; }
                if (msg is ShowPopupMsg popup) { PopupLink.OnPopup(popup); return; }
                if (msg is CampaignEndMsg end) { PopupLink.OnCampaignEnd(end); return; }
                if (msg is HashReqMsg hreq)
                {
                    Replication.WorldHash.OnHashReq(_runner, hreq);
                    return;
                }
                HelloAckMsg ack = msg as HelloAckMsg;
                if (ack == null) { return; }

                if (ack.Accepted)
                {
                    _state = State.InSession;
                    Rejoin.OnAccepted();
                    _retryWatch.Reset();
                    _ackWatch.Reset();
                    Log.Info("session guest: HelloAck accept sid=" + MsgCodec.ShortId(msg.SessionId));
                }
                else
                {
                    _state = State.Rejected;
                    string why = !string.IsNullOrEmpty(ack.Detail) ? ack.Detail : ack.RejectReason.ToString();
                    Log.Info("session guest: join rejected: " + why);
                    int retryMs = DebugSettings.GetInt("joinRetryMs", 0);
                    if (retryMs > 0)
                    {
                        _retryWatch.Restart();
                    }
                    else if (!Rejoin.OnRejected(ack.RejectReason) && MirrorState.Mode != MirrorMode.Off)
                    {
                        SaveReceiver.Reset(); // no way back: let go of the held map
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Exception("session guest msg " + (msg != null ? msg.Type.ToString() : "?"), ex);
            }
        }

        /// <summary>
        /// Runner.Update seam: while Rejected and still connected, re-send
        /// Hello every x2coop.joinRetryMs ms (off by default - a dev-loop
        /// convenience, not shipping behaviour). Also bounds AwaitingAck: no
        /// HelloAck within x2coop.ackTimeoutMs (default 10 s) drops to Idle so
        /// the guest is never stuck "joining" (T2.5).
        ///
        /// T3.6 adds the resync drivers: a -&gt;Active transition restarts the
        /// periodic clock and flushes a deferred resync (HostReturned arriving
        /// mid-stream), and x2coop.resyncMinutes (default 0 = off) re-requests
        /// a full save while a session mirror is Active and the host is on
        /// strategy. A resync in flight reads Receiving/PendingActivate, so
        /// the timer can never stack requests.
        /// </summary>
        public static void Tick()
        {
            Reports.ReportLink.Tick(_runner);
            try
            {
                // T5.3-r2 (live verify): a LOCAL transport Stop() clears the
                // event queue before Runner can drain it (NetTransport.Stop)
                // so no Disconnected NetEvent ever reaches OnNetEvent - the
                // Runner backstop clears the sid but _state/MirrorMode and
                // every session-scoped replication latch (DeltaSink
                // watermark, StateApplier map+pending+poison, firewall /
                // pick-gate counters, the SaveSuppress LoadGame block) would
                // stay armed for a session that no longer exists: the mirror
                // stays frozen Active and guest-local loads stay blocked
                // forever. Detect the dead guest transport here and run the
                // same end-of-session reset the disconnect path runs.
                NetTransport tNow = _runner != null ? _runner.Transport : null;
                if ((tNow == null || tNow.CurrentRole != NetTransport.Role.Guest
                        || !tNow.IsRunning)
                    && (_state != State.Idle || Rejoin.Busy
                        || (MirrorState.Mode != MirrorMode.Off && MirrorState.Mode != MirrorMode.Ended)))
                {
                    Log.Info("session guest: transport stopped"
                        + " (state=" + _state + " mode=" + MirrorState.Mode
                        + ") - session end reset");
                    if (_state == State.InSession) { GuestExit.NoteReason(ExitReason.Left); }
                    EndSessionToIdle();
                }
                if (!Rejoin.Tick(tNow)) { EndSessionToIdle(); }
                TickNoSave();
                SaveReceiver.Tick(_runner); // T3.3 mirror-load pump (world wait + activate)
                Replication.DeltaSink.Tick(); // T5.2 delta-rx stats line
                Replication.StateApplier.Tick(); // T5.3 drain pending deltas into the mirror world
                Battle.BattleCues.Tick();
                Battle.BattleBlasts.Tick();
                Battle.BattleTalk.Tick();
                Battle.BattleGoals.Tick();
                Battle.BattleClicks.Tick();

                MirrorMode mode = MirrorState.Mode;
                bool justActivated = mode == MirrorMode.Active && _lastMode != MirrorMode.Active;
                if (mode == MirrorMode.Detached && _lastMode == MirrorMode.Active && Rejoin.Shown)
                {
                    // The player left the held map while we were reconnecting. Do not drag them back.
                    Log.Info("session guest: left the map while reconnecting");
                    EndSessionToIdle();
                    return;
                }
                if (mode != _lastMode
                    && (mode == MirrorMode.Detached || mode == MirrorMode.Off))
                {
                    // r1 review (item 4): a deferred resync latched mid-stream
                    // must not survive a detach/fail - otherwise the NEXT
                    // manual resync's activation fires a second, redundant
                    // request. Detached rejoin is the explicit Resync button.
                    _resyncOnActivate = false;
                    _resyncOnReturn = false;
                }
                _lastMode = mode;
                if (justActivated)
                {
                    if (_state == State.InSession) { Rejoin.OnMirrorActive(); }
                    _resyncWatch.Restart();
                    // Watching the battle: the host is not away, so repairs may be asked for.
                    if (Battle.BattleMirror.Watching) { _hostBusy = false; }
                    if (_resyncOnActivate)
                    {
                        _resyncOnActivate = false;
                        RequestResync(ResyncReason.HostRequested,
                            "host returned during mirror load");
                    }
                }
                if (_resyncOutstanding
                    && _resyncReqWatch.ElapsedMilliseconds
                        > DebugSettings.GetInt("resyncReqStaleMs", DefaultResyncReqStaleMs))
                {
                    // The host never answered (its queued offer aborted
                    // silently while off-strategy, or it wedged). Reliable-
                    // ordered delivery means the request arrived; unlatch so
                    // the next trigger is not starved forever.
                    _resyncOutstanding = false;
                    Log.Warn("session guest: ResyncReq unanswered - guard released");
                }
                float resyncMins = DebugSettings.GetFloat("resyncMinutes", 0f);
                if (resyncMins > 0f && _state == State.InSession
                    && mode == MirrorMode.Active && !_hostBusy
                    && _resyncWatch.IsRunning
                    && _resyncWatch.ElapsedMilliseconds >= (long)(resyncMins * 60000f))
                {
                    _resyncWatch.Restart();
                    RequestResync(ResyncReason.HostRequested,
                        "periodic resyncMinutes=" + resyncMins);
                }

                if (_state == State.AwaitingAck && _ackWatch.IsRunning)
                {
                    int ackTimeoutMs = DebugSettings.GetInt("ackTimeoutMs", 10000);
                    if (ackTimeoutMs > 0 && _ackWatch.ElapsedMilliseconds >= ackTimeoutMs)
                    {
                        _ackWatch.Reset();
                        _state = State.Idle;
                        Log.Warn("session guest: no HelloAck within "
                            + ackTimeoutMs + "ms - back to idle");
                        if (!Rejoin.OnNoAnswer() && MirrorState.Mode != MirrorMode.Off) { EndSessionToIdle(); }
                        return;
                    }
                }
                if (_state != State.Rejected || !_retryWatch.IsRunning) { return; }
                int retryMs = DebugSettings.GetInt("joinRetryMs", 0);
                if (retryMs <= 0) { _retryWatch.Reset(); return; }
                if (_retryWatch.ElapsedMilliseconds < retryMs) { return; }
                NetTransport t = _runner != null ? _runner.Transport : null;
                if (t == null || t.CurrentRole != NetTransport.Role.Guest
                    || t.ServerPeerId < 0 || !t.IsConnected(t.ServerPeerId))
                {
                    _state = State.Idle;
                    _retryWatch.Reset();
                    return;
                }
                _retryWatch.Restart();
                Log.Info("session guest: retrying hello");
                SendHello();
            }
            catch (Exception ex)
            {
                Log.Exception("session guest tick", ex);
            }
        }

        /// <summary>
        /// T3.6: send ResyncReq on behalf of an external trigger - the Resync
        /// button (ManualRequest), HostReturned or the resyncMinutes timer
        /// (both HostRequested). Reuses SaveReceiver.SendResyncReq so every
        /// resync shares one wire path + the Resyncing banner flip. Externally
        /// -requested resyncs get a fresh failure-retry budget
        /// (SaveReceiver.NoteExternalResync) - only failure-driven retries are
        /// counted, so a broken stream still bounds instead of looping.
        ///
        /// T3.6-r1 (review I1) single-flight + debounce:
        ///   - _hostBusy: a sent request can only queue a host-side offer that
        ///     starves on WorldReady until the host returns - defer to
        ///     _resyncOnReturn so HostReturned collapses it into the one
        ///     auto-resync instead of double-streaming.
        ///   - Receiving/PendingActivate: a stream is already in flight; the
        ///     request is satisfied by it, not by a re-queue that resets the
        ///     receive buffer mid-transfer.
        ///   - _resyncOutstanding: the request is already on the wire waiting
        ///     for its SaveOffer - merge.
        ///   - x2coop.resyncReqMinMs debounce after completion so click-spam
        ///     can't pipeline N full re-streams.
        /// </summary>
        public static bool RequestResync(ResyncReason reason, string detail) { return RequestResync(reason, detail, false); }

        private static bool RequestResync(ResyncReason reason, string detail, bool wantsBackIn)
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (_runner == null || t == null || t.CurrentRole != NetTransport.Role.Guest
                || t.ServerPeerId < 0 || !t.IsConnected(t.ServerPeerId)
                || _state != State.InSession)
            {
                Log.Warn("session guest: ResyncReq skipped - not in a session");
                return false;
            }
            if (_saveRefused)
            {
                if (!_refusalLogged) { Log.Info("session guest: ResyncReq held back, the save was refused - waiting for the player: " + detail); }
                _refusalLogged = true;
                return false;
            }
            if (wantsBackIn) { _resyncOnReturn = true; } // whatever becomes of this request
            if (_hostBusy && !wantsBackIn)
            {
                _resyncOnReturn = true;
                Log.Info("session guest: ResyncReq deferred (host busy, fires on HostReturned): "
                    + detail);
                return false;
            }
            MirrorMode mode = MirrorState.Mode;
            if (mode == MirrorMode.Receiving || mode == MirrorMode.PendingActivate)
            {
                Log.Info("session guest: ResyncReq skipped - stream already in flight ("
                    + mode + "): " + detail);
                return false;
            }
            if (_resyncOutstanding)
            {
                Log.Info("session guest: ResyncReq merged - request already outstanding: " + detail);
                return false;
            }
            int minMs = DebugSettings.GetInt("resyncReqMinMs", DefaultResyncReqMinMs);
            if (minMs > 0 && _resyncReqWatch.IsRunning
                && _resyncReqWatch.ElapsedMilliseconds < minMs)
            {
                Log.Info("session guest: ResyncReq debounced (<" + minMs + "ms since send): " + detail);
                return false;
            }
            SaveReceiver.NoteExternalResync();
            // SendResyncReq -> NoteResyncSent latches the single-flight flag
            // on an actual wire send (internal failure retries take the same
            // latch so manual requests can't race them either).
            return SaveReceiver.SendResyncReq(_runner, reason, detail);
        }

        // The save itself was turned down, so the next copy would be too. Every request stops the
        // host's clock while the save is written, so nothing asks again until the player does.
        private static bool _saveRefused, _refusalLogged;

        /// <summary>For the panel: the map is missing because the guest turned the save down.</summary>
        internal static bool SaveRefused => _saveRefused;

        /// <summary>SaveReceiver: a save arrived whole and was not loaded, because of what is in it.</summary>
        internal static void NoteSaveRefused()
        {
            _saveRefused = true;
            _refusalLogged = false;
            _resyncOnActivate = _resyncOnReturn = false;
            Log.Info("session guest: save refused - not asking again by itself");
        }

        /// <summary>The player asks for a fresh copy (panel button).</summary>
        internal static bool RequestResyncByPlayer()
        {
            if (_saveRefused) { Log.Info("session guest: the player asks for the refused save again"); }
            _saveRefused = false;
            // One who quit to the main menu may have left a battle that still goes on, and the host can send that at
            // once. With nothing to send the host ignores it.
            return RequestResync(ResyncReason.ManualRequest, "manual resync button", MirrorState.Mode == MirrorMode.Detached);
        }

        /// <summary>The campaign ended and the guest has seen it: end the session here, as HostEnded does.</summary>
        /// <summary>Guest, let in while the host is in a mission: nothing on screen yet, and a copy of the host's game will come.</summary>
        internal static bool WaitingForCopy { get { return _state == State.InSession && MirrorState.Mode == MirrorMode.Off; } }

        /// <summary>The host's copy is here, but the guest's own campaign is open: keep that one.</summary>
        internal static void LeaveOwnCampaignOpen()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (t != null && t.CurrentRole == NetTransport.Role.Guest && t.ServerPeerId >= 0) { t.Disconnect(t.ServerPeerId); }
            EndSessionToIdle();
            GuestExit.Notice(GuestExit.OwnCampaignText);
        }

        internal static void LeaveFinishedCampaign()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (t != null && t.CurrentRole == NetTransport.Role.Guest && t.ServerPeerId >= 0) { t.Disconnect(t.ServerPeerId); }
            GuestExit.NoteReason(ExitReason.CampaignOver);
            EndSessionToIdle();
        }

        /// <summary>The host is off the map (HostLeftStrategy seen, HostReturned not yet).</summary>
        internal static bool HostBusy => _hostBusy;
        internal static bool HostAway => _hostAway;

        /// <summary>What an order answers while <see cref="HostBusy"/>: the host's game has no map to carry it out on.</summary>
        internal const string HostBusyText = "Your friend is in a battle or a menu. Try again when they are back.";

        /// <summary>
        /// A mirror load failed while the host is off the map. There is nothing to
        /// stream now, so the retry goes out with HostReturned.
        /// </summary>
        internal static void RetryOnReturn()
        {
            _resyncOnReturn = true;
            _resyncOnActivate = false; // one of the two is enough
            _lastMode = MirrorState.Mode; // Tick drops the request on a new detach; this one is wanted
        }

        /// <summary>
        /// Latch for the single-flight guard - SaveReceiver.SendResyncReq
        /// calls it on every wire send (external requests AND internal
        /// failure retries), so "in flight" means "a request is out there",
        /// not just a button press.
        /// </summary>
        internal static void NoteResyncSent()
        {
            _resyncOutstanding = true;
            _resyncReqWatch.Restart();
        }

        /// <summary>No answer will come to the request that is out there: the next one is not a repeat of it.</summary>
        internal static void DropResyncRequest()
        {
            _resyncOutstanding = false;
            _resyncReqWatch.Reset();
        }

        /// <summary>
        /// T3.6-r1 panel seam: a ResyncReq is on the wire unanswered. The
        /// Resync button greys while this or a stream (Mode Receiving /
        /// PendingActivate) is live; the stale timeout above re-arms it so a
        /// silently-dropped request can't wedge the recovery button.
        /// </summary>
        internal static bool ResyncRequestInFlight => _resyncOutstanding;

        /// <summary>
        /// T3.6: the guest's ACTIVE mirror world died mid-session (SaveReceiver
        /// detach path) - tell the host via SessionNotice{GuestMirrorLost} so
        /// its bookkeeping knows the mirror is gone, and surface the loss on
        /// the panel (Resync button rejoins).
        /// </summary>
        internal static void NotifyMirrorLost()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (_runner == null || t == null || t.CurrentRole != NetTransport.Role.Guest
                || t.ServerPeerId < 0 || !t.IsConnected(t.ServerPeerId)
                || _state != State.InSession)
            {
                return;
            }
            byte[] wire = MsgCodec.Encode(new SessionNoticeMsg
            {
                SessionId = _runner.SessionId,
                Notice = SessionNoticeKind.GuestMirrorLost,
            });
            if (wire != null && t.Send(t.ServerPeerId, MsgCodec.ChannelFor(MsgType.SessionNotice),
                wire, 0, wire.Length, DeliveryMethod.ReliableOrdered))
            {
                Log.Info("session guest: SessionNotice{GuestMirrorLost} sent");
            }
            try { UI.CoopPanel.NoteMirrorLost(); }
            catch (Exception ex) { Log.Exception("session guest ui-note", ex); }
        }

        /// <summary>
        /// Build + send the Hello (SessionId stays Guid.Empty - pre-session).
        /// Public so T2.4's Join button can re-drive it; also used by retries.
        /// </summary>
        public static void SendHello()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (t == null || t.CurrentRole != NetTransport.Role.Guest || t.ServerPeerId < 0)
            {
                return;
            }
            if (!GuestExit.MayJoin())
            {
                _state = State.Idle;
                t.Disconnect(t.ServerPeerId);
                return;
            }
            Rejoin.SendClaim(t);
            var hello = new HelloMsg { SessionId = Guid.Empty };
            SessionHello.Collect(hello);
            byte[] data = MsgCodec.Encode(hello);
            if (data == null)
            {
                Log.Warn("session guest: hello encode failed");
                return;
            }
            if (t.Send(t.ServerPeerId, MsgCodec.ChannelFor(MsgType.Hello),
                data, 0, data.Length, DeliveryMethod.ReliableOrdered))
            {
                _state = State.AwaitingAck;
                _ackWatch.Restart();
                Log.Info("session guest: hello sent len=" + data.Length
                    + " modVer=" + hello.ModVersion
                    + " gameVer=" + hello.GameVersion
                    + " packs=" + (hello.Packs != null ? hello.Packs.Length : 0));
            }
        }
    }
}
