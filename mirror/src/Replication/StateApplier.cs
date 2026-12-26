using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Artitas;
using FullSerializer;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Replication
{
    /// <summary>
    /// T4.1 scope flag + T5.3 StateApplier (guest side): decodes the host's
    /// StateDelta/PosDelta ops and mutates the mirror world so it tracks the
    /// authoritative host.
    ///
    /// Scope contract (unchangeable without re-reviewing the firewall):
    ///  - <see cref="InScope"/> is true ONLY inside <see cref="Scope"/>'s
    ///    using-block, and only on the thread that opened it - all world
    ///    access is Unity main thread (spec section 4, R10), so a plain
    ///    static bool is enough; no ThreadStatic, no locking.
    ///  - While InScope, MirrorFirewall lets ApplyComponentMutation /
    ///    DeleteEntityImmediately / UnsafeDeleteEntity / CreateEntity
    ///    through (host-authoritative state landing on the guest mirror).
    ///    T5.4 refines the carve-out to PER-OP: <see cref="InFlightOp"/>
    ///    marks which op is mid-apply and arms its terminal mutation key, so
    ///    the firewall passes exactly the op's own write and classifies the
    ///    rest - Direct (the op), Internal (applier bookkeeping phase) or
    ///    Cascade (listener writes). Serializable non-whitelisted cascades
    ///    are dropped when x2coop.cascadeFirewall=1 (the host streams its
    ///    own cascade results as ops anyway); the measurement that decided
    ///    this is in MODLOG T5.4.
    ///  - Scope() nests: each Dispose restores the PREVIOUS flag value, so
    ///    an inner using can't accidentally unlatch an outer scope. If a
    ///    scope ever leaks (no Dispose), the firewall stays open - every
    ///    mutation below runs inside a `using` so a throw still closes it.
    ///
    /// Apply pipeline (T5.3):
    ///  - <see cref="Enqueue"/>/<see cref="EnqueuePos"/>: DeltaSink feeds
    ///    decoded, session-gated, continuity-checked messages here from
    ///    inside Runner.DrainNetEvents (already on the main thread).
    ///  - <see cref="Tick"/>: SessionClient.Tick calls this every frame -
    ///    inside Runner.Update, AFTER Transport.PollEvents + DrainNetEvents
    ///    (the literal task seam). Drains the pending queue into the mirror
    ///    world when and only when MirrorMode == Active, the world is live,
    ///    and !world.IsMutationDelayed() (R10's defensive gate - it never
    ///    fires at this seam, and a wrong-time apply would corrupt anyway).
    ///  - Ops apply in wire order inside ONE Scope per drain call:
    ///    CreateEntity/DeleteEntity resolve through <see cref="EntityIdMap"/>
    ///    (identity bind for baseline ids, placeholder via
    ///    World.CreateEntity() for anything else - never ForceCreateEntity);
    ///    SetComponent resolves the FullName through
    ///    <see cref="ComponentTypeResolver"/> (world registry first, then
    ///    Type.GetType, then an assembly scan with generic-arity parsing),
    ///    deserializes the fsData payload with our own serializer, and calls
    ///    entity.Add(component, componentId) - Add already passes the live
    ///    component as `previous` to MutateComponentOnEntity (Entity.cs:
    ///    33452), so replace-in-place needs NO remove-then-add;
    ///    RemoveComponent resolves the type in the world's registry (no
    ///    registration side effects - an unregistered-on-guest type cannot
    ///    exist on the entity) and calls entity.Remove(componentId).
    ///  - The deserializer is the guest's own fsSerializer:
    ///    CommonSerializationSystem.SetupSerializer(new fsSerializer(),
    ///    world: null) skips the game's EntityConverter (whose CreateInstance
    ///    ForceCreateEntity(hostId)s), then <see cref=
    ///    "MappingEntityConverter"/> maps host entity ids through the map.
    ///    The host serialized under AssetDescriptor.EnterSaveSerialization -
    ///    that flag only rewrites emitted $next tokens, so the guest needs
    ///    no matching scope to read them.
    ///  - Sequence integrity is DeltaSink's job (it owns the watermark and
    ///    the gap counter); a forward jump calls <see cref="NoteStreamBroken"/>
    ///    which poisons the stream: pending + incoming deltas drop until a
    ///    fresh baseline lands (world rebind clears the latch), because
    ///    applying post-gap ops would spread the missing delta's divergence.
    ///    DeltaSink escalates the gap to SessionClient.RequestResync;
    ///    while poisoned, Tick keeps nudging the guarded resync path on a
    ///    ~2.5 s cadence (single-flight/debounce absorb repeats) so a
    ///    silently-dropped request cannot wedge the mirror forever.
    ///  - PosDelta ops ride through <see cref="PosCoalescer"/>: latest
    ///    seq-per-key wins, stale packets die unapplied, and pos ops never
    ///    spawn placeholders (a position write for an entity the guest
    ///    lacks is a no-op - resurrecting it would leak a ghost).
    ///
    /// Fail-open everywhere: an op-level exception is counted + logged
    /// (first few per tag), the op drops, the delta continues - UNLESS the
    /// throw leaked the world's mutation-delay flag (a crash inside
    /// World.MutateComponentOnEntity skips the Pop that clears it; seen
    /// live: one EntityMutationException left the mirror delayed for good).
    /// A leaked flag poisons the stream into resync immediately; a stuck
    /// flag from any other cause trips the applyDelayPoisonMs watchdog
    /// (default 30 s) for the same recovery. A Tick-level fault logs once
    /// per tag per session. Counters feed the "apply-stats"
    /// line (x2coop.applyStatsMs) and the per-message "apply seq=...
    /// latencyMs=..." line (x2coop.applyLogEach, default on).
    /// </summary>
    internal static class StateApplier
    {
        /// <summary>True while a StateApplier apply is running on this thread's call stack.</summary>
        public static bool InScope { get; private set; }

        /// <summary>Open an apply scope. Always pair with `using`.</summary>
        public static IDisposable Scope()
        {
            return new ScopeToken();
        }

        private sealed class ScopeToken : IDisposable
        {
            private readonly bool _previous;
            private bool _disposed;

            public ScopeToken()
            {
                _previous = InScope;
                InScope = true;
            }

            public void Dispose()
            {
                if (_disposed) { return; }
                _disposed = true;
                InScope = _previous;
            }
        }

        // ---- T5.3 knobs ----------------------------------------------------
        private const int DefaultOpsPerFrame = 4096;   // x2coop.applyOpsPerFrame
        private const int DefaultPendingCap = 4096;    // x2coop.applyPendingCap (queued msgs)
        private const int DefaultDelayPoisonMs = 30000;// x2coop.applyDelayPoisonMs (stuck flag watchdog)
        private const long ResyncNudgeMs = 2500;       // poisoned-stream resync re-request cadence
        private const int MaxFailLogs = 8;             // per-tag WARN lines before silence

        // ---- pending state (main thread only) ------------------------------
        private static readonly Queue<StateDeltaMsg> _pending = new Queue<StateDeltaMsg>();
        private static readonly PosCoalescer _pos = new PosCoalescer();

        private static WeakReference<World> _world;
        private static EntityIdMap _map;
        private static fsSerializer _serializer;
        private static readonly Session.SaveGate _gate = TypeGate.Gate();
        private const long MaxPendingBytes = 256L * 1024 * 1024;
        private static long _pendingBytes; // queued since the queue was last empty
        private static MappingEntityConverter _converter;
        private static ComponentTypeResolver _types;
        private static bool _baselineCaptured;

        private static bool _poisoned;
        private static string _poisonDetail;
        private static readonly Stopwatch _poisonNudge = new Stopwatch();
        private static readonly Stopwatch _statsWatch = new Stopwatch();
        private static readonly HashSet<string> _faultLogged = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> _failLogged = new Dictionary<string, int>(StringComparer.Ordinal);
        private static long _lastAppliedSeq;
        private static long _baselineSeq;              // accepted baseline's seq watermark (post-snapshot ops are > this)
        private static long _delayedSinceMs;           // wall ms the delayed gate first held (0 = clear)

        // ---- session counters (reset on session end) ------------------------
        internal static long AppliedDeltas;      // reliable StateDelta messages drained
        internal static long AppliedOps;         // component/entity ops that mutated the world
        internal static long AppliedCreates;
        internal static long AppliedDeletes;
        internal static long AppliedRemoves;
        internal static long AppliedSets;
        internal static long PosMsgs;            // PosDelta messages drained
        internal static long PosOpsApplied;
        internal static long NoopOps;            // idempotent no-ops (dead entity, absent component)
        internal static long FailedOps;          // deserialize/type/apply failures (dropped)
        internal static long DroppedPoisoned;    // ops dropped while the stream is broken
        internal static long DeferredFrames;     // ticks skipped on IsMutationDelayed
        internal static long PendingOverflows;   // times the pending cap tripped
        internal static long Faults;             // caught exceptions anywhere in this class

        // stats-window accumulators
        private static long _winOps, _winDeltas, _winPosOps, _winPosMsgs, _winFail, _winNoop;

        /// <summary>Queued reliable messages waiting for a live mirror.</summary>
        internal static int PendingMsgs { get { return _pending.Count; } }

        /// <summary>
        /// T5.5 seams for <see cref="WorldHash"/>: the entity-id map (host-id
        /// write-back + guest-local detection) and the reliable applied-seq
        /// watermark the guest hashes at.
        /// </summary>
        internal static EntityIdMap Map { get { return _map; } }
        internal static long LastAppliedSeq { get { return _lastAppliedSeq; } }

        // ------------------------------------------------------------------
        // feed (DeltaSink, inside DrainNetEvents - main thread)
        // ------------------------------------------------------------------

        /// <summary>
        /// Queue a decoded, continuity-checked StateDelta for application.
        /// DeltaSink calls this only for strictly-new seqs; a poisoned stream
        /// drops at the door (applying post-gap ops spreads the divergence -
        /// the gap-triggered resync re-baselines instead).
        /// </summary>
        internal static void Enqueue(StateDeltaMsg msg)
        {
            try
            {
                if (msg == null) { return; }
                if (_poisoned || _hostLeft || NoMapWanted)
                {
                    DroppedPoisoned += msg.Ops != null ? msg.Ops.Length : 1;
                    return;
                }
                if (_pending.Count == 0) { _pendingBytes = 0; }
                for (int i = 0; msg.Ops != null && i < msg.Ops.Length; i++)
                {
                    _pendingBytes += 64 + (msg.Ops[i].Payload != null ? msg.Ops[i].Payload.Length : 0);
                }
                if (_pendingBytes > MaxPendingBytes)
                {
                    NoteStreamBroken("pending overflow bytes=" + _pendingBytes);
                    return;
                }
                _pending.Enqueue(msg);
            }
            catch (Exception ex) { Fault("enqueue", ex); }
        }

        /// <summary>Queue a PosDelta's ops into the latest-state coalescer.</summary>
        internal static void EnqueuePos(PosDeltaMsg msg)
        {
            try
            {
                if (msg == null) { return; }
                if (_poisoned || _hostLeft || NoMapWanted)
                {
                    DroppedPoisoned += msg.Ops != null ? msg.Ops.Length : 1;
                    return;
                }
                _pos.Offer(msg);
            }
            catch (Exception ex) { Fault("enqueue-pos", ex); }
        }

        /// <summary>
        /// Reliable-stream continuity broke (DeltaSink saw seq jump forward).
        /// Latch the poisoned state: everything still arriving is post-gap
        /// state computed against a world we diverged from - drop it until a
        /// fresh baseline rebinds.
        /// </summary>
        internal static void NoteStreamBroken(string detail)
        {
            if (_poisoned) { return; }
            _poisoned = true;
            _poisonDetail = detail;
            _poisonNudge.Restart();
            int d = _pending.Count;
            ApplyAhead.Clear();
            _pending.Clear();
            _pos.Clear();
            Log.Warn("apply: delta stream broken (" + (detail ?? "?") + ")"
                + (d > 0 ? " dropped pending=" + d : string.Empty)
                + " - mirror frozen until resync");
            World w = null;
            if (_world != null && _world.TryGetTarget(out w) && w != null)
            {
                _broken = new WeakReference<World>(w);
                Unstick(w);
            }
        }

        private static bool _hostLeft; // our world is not the host's any more

        /// <summary>Nothing more comes for the world on screen: the host left it or stopped sending it, and no new copy was offered yet.</summary>
        internal static bool HostLeft { get { return _hostLeft; } }

        /// <summary>
        /// The guest left the map, or could not load it, and has not asked for a new copy. Changes have
        /// nowhere to go, so none are kept: a full queue counts as a broken stream, and that used to
        /// fetch the map by itself and pull the player out of the main menu.
        /// </summary>
        private static bool NoMapWanted
        {
            get { return MirrorState.Mode == MirrorMode.Detached && !SessionClient.ResyncRequestInFlight; }
        }

        /// <summary>
        /// The host left the map. Its next world reuses these entity ids for other
        /// things, so nothing more may reach this mirror. The next baseline reopens
        /// the stream; until it is here, keep asking once the host is back.
        /// </summary>
        internal static void NoteHostLeft()
        {
            _hostLeft = true;
            _leftNudge.Restart();
            DropPending();
            Log.Info("apply: host left the map - mirror held until the next baseline");
        }

        private static readonly Stopwatch _leftNudge = new Stopwatch();

        private static WeakReference<World> _broken; // last world abandoned half-applied

        internal static bool IsBroken(World w)
        {
            World b;
            return w != null && _broken != null && _broken.TryGetTarget(out b) && ReferenceEquals(b, w);
        }

        /// <summary>
        /// A mutation that threw leaves the world latched as mutation-delayed. The UI
        /// refuses to dispose in that state, so the old geoscape would outlive the resync
        /// and crash the game on the next mouse move. The world is about to be replaced:
        /// drop its half-applied work and release the latch.
        /// </summary>
        internal static void Unstick(World w)
        {
            try
            {
                if (w == null || w.Disposed || !w.IsMutationDelayed()) { return; }
                const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic;
                object stack = typeof(World).GetField("_mutationStack", f).GetValue(w);
                Type t = stack.GetType();
                foreach (string n in new[] { "_workTop", "_incomingCount", "_postLayerDepth", "_postActionTop" })
                {
                    t.GetField(n, f).SetValue(stack, 0);
                }
                t.GetField("_isMutationDelayed", f).SetValue(stack, false);
                Log.Info("apply: released the stuck mutation latch world=" + WorldTag(w));
            }
            catch (Exception ex) { Log.Exception("apply unstick", ex); }
        }

        /// <summary>
        /// A SaveOffer was accepted (SaveReceiver armed the stream): record
        /// its seq watermark so rebind keeps post-snapshot deltas
        /// (seq &gt; baselineSeq - the snapshot does NOT contain them)
        /// instead of dropping them with the stale tail, and reopen a
        /// poisoned queue - the baseline is the recovery the poison was
        /// waiting for. The sink's watermark moves at the same time.
        /// </summary>
        internal static void NoteBaselineSeq(long baselineSeq)
        {
            try
            {
                _baselineSeq = baselineSeq;
                _hostLeft = false;
                int trimmed = TrimPendingToBaseline();
                if (_poisoned)
                {
                    _poisoned = false;
                    _poisonDetail = null;
                    _poisonNudge.Reset();
                    Log.Info("apply: baseline seq=" + baselineSeq
                        + " adopted - poison cleared, stream reopened"
                        + (trimmed > 0 ? " (trimmed stale=" + trimmed + ")" : string.Empty));
                }
                else if (trimmed > 0)
                {
                    Log.Info("apply: baseline seq=" + baselineSeq
                        + " adopted - trimmed stale pending=" + trimmed);
                }
            }
            catch (Exception ex) { Fault("baseline-seq", ex); }
        }

        // ------------------------------------------------------------------
        // pump (SessionClient.Tick, inside Runner.Update after PollEvents)
        // ------------------------------------------------------------------

        /// <summary>
        /// Per-frame guest-side apply pump. Resolves the live mirror world
        /// (rebinding the map/serializer whenever the world instance swaps -
        /// a resync baseline IS a new world), gates on MirrorMode.Active +
        /// !IsMutationDelayed (R10), and drains inside one Scope.
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (MirrorState.Mode == MirrorMode.Off)
                {
                    LazyReset("mode off");
                    return;
                }
                World w = SaveReceiver.MirrorWorld;
                World cur = ResolveWorld();
                if (!ReferenceEquals(cur, w))
                {
                    Rebind(w);
                    cur = w;
                }
                if (NoMapWanted) { DropPending(); return; } // the next save starts the stream again
                if (_poisoned)
                {
                    // Frozen until the new baseline lands. Re-nudge the
                    // guarded resync path on a slow cadence - its
                    // single-flight/debounce/stream-in-flight checks absorb
                    // repeats, so this can never stack requests.
                    DropPending();
                    if (!_poisonNudge.IsRunning || _poisonNudge.ElapsedMilliseconds > ResyncNudgeMs)
                    {
                        _poisonNudge.Restart();
                        SessionClient.RequestResync(ResyncReason.MissedDelta,
                            _poisonDetail ?? "delta stream broken");
                    }
                    return;
                }
                if (_hostLeft && MirrorState.Mode == MirrorMode.Active && !SessionClient.HostBusy
                    && !SessionClient.ResyncRequestInFlight && _leftNudge.ElapsedMilliseconds > ResyncNudgeMs)
                {
                    _leftNudge.Restart();
                    SessionClient.RequestResync(ResyncReason.HostRequested, "host returned, no baseline yet");
                }
                // The pending cap applies in every mode - an apply backlog
                // the drain can never catch up on is as lost as a wire gap.
                HoldCheck();
                if (_poisoned) { return; } // the cap just poisoned us
                if (w == null || w.Disposed
                    || MirrorState.Mode != MirrorMode.Active)
                {
                    // Mid-stream / pending-activate / detached: hold ops for
                    // the upcoming (or just-binding) world, bounded by the cap.
                    PumpStats();
                    return;
                }
                try
                {
                    if (w.IsMutationDelayed())
                    {
                        DeferredFrames++;
                        // The flag is a latch, not a window marker: a crash
                        // inside MutateComponentOnEntity skips the Pop that
                        // clears it, leaving the world mutation-delayed
                        // forever (seen live, r3 verify). Apply must not
                        // starve silently - bound the stall and resync.
                        if (_delayedSinceMs == 0)
                        {
                            _delayedSinceMs = Environment.TickCount;
                        }
                        else if (Environment.TickCount - _delayedSinceMs
                            > DebugSettings.GetInt("applyDelayPoisonMs", DefaultDelayPoisonMs))
                        {
                            NoteStreamBroken("world stuck mutation-delayed >"
                                + DebugSettings.GetInt("applyDelayPoisonMs", DefaultDelayPoisonMs)
                                + "ms (leaked flag)");
                        }
                        return;
                    }
                }
                catch (Exception ex) { Fault("delayed-check", ex); return; }
                _delayedSinceMs = 0;
                EnsureBound(w);
                if (_map == null || _serializer == null) { return; }
                if (!_baselineCaptured)
                {
                    _baselineCaptured = true;
                    try
                    {
                        _map.BaselineAllocated = w.EntityManager.AllocatedEntitiesCount();
                        foreach (Entity e in w.FindAllEntitiesMatching(
                            Matcher.All<Artitas.Components.ExcludeFromSerializationComponent>()))
                        {
                            _map.BaselineLocals.Add(e.ID);
                        }
                        foreach (int id in MirrorFirewall.MadeIn(w)) { _map.BaselineLocals.Add(id); }
                    }
                    catch (Exception ex) { Fault("baseline", ex); }
                    Log.Info("apply: baseline captured allocated="
                        + (_map.BaselineAllocated == int.MaxValue ? -1 : _map.BaselineAllocated)
                        + " locals=" + _map.BaselineLocals.Count
                        + " world=" + WorldTag(w));
                }
                long perf = Perf.Now - Perf.Used(Perf.Part.Hash); // a hash taken between messages is not apply time
                Drain(w);
                Perf.Add(Perf.Part.Apply, perf + Perf.Used(Perf.Part.Hash));
                PumpStats();
            }
            catch (Exception ex) { Fault("tick", ex); }
        }

        // ------------------------------------------------------------------
        // drain + per-op apply (inside Scope - firewall passes these)
        // ------------------------------------------------------------------

        private static void Drain(World w)
        {
            if (_pending.Count == 0 && _pos.PendingCount == 0) { return; }
            int budget = DebugSettings.GetInt("applyOpsPerFrame", DefaultOpsPerFrame);
            if (budget < 1) { budget = 1; }
            int used = 0;
            _groupLeft = 0; // a group never outlives one drain
            long stopAt = ApplyAhead.StopAt(_pending.Count);
            using (Scope())
            {
                while (_pending.Count > 0 && (used < budget || _groupLeft > 0))
                {
                    if (_groupLeft == 0)
                    {
                        // One host tick may span several messages. Take it whole or not yet.
                        _groupLeft = NextGroupSize();
                        if (_groupLeft == 0) { break; }
                        if (!ApplyAhead.Ready(_pending, _groupLeft, stopAt, ReadAhead))
                        {
                            _groupLeft = 0;
                            return; // positions wait too: they must stay newer than the tick
                        }
                        ClearSeeds(w);
                        _seedsArmed = DebugSettings.GetInt("seed", 1) != 0;
                    }
                    _groupLeft--;
                    StateDeltaMsg msg = _pending.Dequeue();
                    if (msg.Seq <= _lastAppliedSeq)
                    {
                        NoopOps++; // strictly-new is the sink's contract; this is belt
                        continue;
                    }
                    _lastAppliedSeq = msg.Seq;
                    int ok = 0, noop = 0, fail = 0;
                    int n = msg.Ops != null ? msg.Ops.Length : 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (_seedsArmed && (msg.Ops[i].Kind == DeltaOpKind.SetComponent
                            || msg.Ops[i].Kind == DeltaOpKind.RemoveComponent))
                        {
                            _seedsArmed = false; // creates and deletes come first in a tick
                            long seed = Perf.Now;
                            SeedGroup(w, msg, i);
                            Perf.Add(Perf.Part.Seed, seed);
                        }
                        OpResult r = ApplyOp(w, msg.Ops[i], posLane: false, ready: ApplyAhead.Take(msg.Ops, i));
                        if (r == OpResult.Applied) { ok++; }
                        else if (r == OpResult.Noop) { noop++; }
                        else { fail++; }
                        if (_poisoned) { ClearSeeds(w); return; } // op-level corruption: stop mutating
                    }
                    if (_groupLeft == 0) { ClearSeeds(w); ApplyAhead.Clear(); }
                    used += n;
                    AppliedDeltas++;
                    AppliedOps += ok;
                    _winDeltas++;
                    _winOps += ok;
                    _winNoop += noop;
                    _winFail += fail;
                    if (LogEach())
                    {
                        Log.Info("apply seq=" + msg.Seq
                            + " ops=" + ok + "/" + n
                            + (noop > 0 ? " noop=" + noop : string.Empty)
                            + (fail > 0 ? " FAIL=" + fail : string.Empty)
                            + " latencyMs=" + LatencyMs(msg.HostSendTicks));
                    }
                    // T5.5: a pending HashReq for exactly this seq fires its
                    // guest hash NOW - inside the drain, between messages -
                    // so "state at seq N" is captured before msg N+1 applies
                    // even when the wire already queued it. The call is
                    // self-guarded (no pending req = one empty check).
                    WorldHash.GuestWatermark(msg.Seq);
                }
                // latest-state lane: reliable ops first (a pos op may target
                // an entity this drain just created).
                List<DeltaOp> posOps = _pos.Drain();
                if (posOps.Count > 0)
                {
                    int ok = 0, noop = 0, fail = 0;
                    for (int i = 0; i < posOps.Count; i++)
                    {
                        OpResult r = ApplyOp(w, posOps[i], posLane: true);
                        if (r == OpResult.Applied) { ok++; }
                        else if (r == OpResult.Noop) { noop++; }
                        else { fail++; }
                        if (_poisoned) { return; } // op-level corruption: stop mutating
                    }
                    PosMsgs++;
                    PosOpsApplied += ok;
                    _winPosMsgs++;
                    _winPosOps += ok;
                    _winNoop += noop;
                    _winFail += fail;
                    if (LogEach())
                    {
                        Log.Info("apply-pos seq=" + _pos.LastMsgSeq
                            + " ops=" + ok + "/" + posOps.Count
                            + (noop > 0 ? " noop=" + noop : string.Empty)
                            + (fail > 0 ? " FAIL=" + fail : string.Empty)
                            + " latencyMs=" + LatencyMs(_pos.LastMsgTicks));
                    }
                }
            }
        }

        private enum OpResult : byte { Applied, Noop, Failed }

        // ------------------------------------------------------------------
        // seeding: a game listener that reacts to one op may read components that
        // arrive later in the same host tick. The host had them all; so must we.
        // Values go into component storage without notifying anyone (Has() stays
        // false), and each is taken out again right before its own Add.
        // ------------------------------------------------------------------

        private static int _groupLeft;      // messages of the current host tick still queued
        private static bool _seedsArmed;
        private static readonly Dictionary<long, IComponent> _seeds = new Dictionary<long, IComponent>();

        private static long SeedKey(int gid, int cid) { return ((long)gid << 32) | (uint)cid; }

        /// <summary>Messages up to the end of the first host tick, or 0 if it is incomplete.</summary>
        private static int NextGroupSize()
        {
            int n = 0;
            foreach (StateDeltaMsg m in _pending)
            {
                n++;
                if (!m.More) { return n; }
            }
            return 0;
        }

        private static void SeedGroup(World w, StateDeltaMsg first, int from)
        {
            int left = _groupLeft;
            using (InFlightOp.Begin(InFlightOp.Kind.Set))
            {
                SeedOps(w, first.Ops, from);
                if (left > 0)
                {
                    foreach (StateDeltaMsg m in _pending)
                    {
                        SeedOps(w, m.Ops, 0);
                        if (--left == 0) { break; }
                    }
                }
            }
            if (_seeds.Count > 1000)
            {
                Log.Info("apply: large host tick, seeded=" + _seeds.Count + " msgs=" + (_groupLeft + 1));
            }
        }

        private static void SeedOps(World w, DeltaOp[] ops, int from)
        {
            for (int i = from; ops != null && i < ops.Length; i++)
            {
                if (ops[i].Kind != DeltaOpKind.SetComponent) { continue; }
                try
                {
                    int gid;
                    EntityIdMap.Result r = _map.Resolve(ops[i].EntityId, forWrite: false, out gid);
                    if (r == EntityIdMap.Result.Missing || gid < 0) { continue; }
                    Type t = _types.Resolve(ops[i].ComponentType, WorldTypes(w));
                    if (!TypeGate.Component(t, t != null && MirrorFirewall.IsTypeExcluded(t))) { continue; }
                    if (t == typeof(Common.Components.GameObjectComponent)) { continue; } // always empty: see ApplySet
                    int cid = w.ComponentManager.FindComponentId(t);
                    long key = SeedKey(gid, cid);
                    if (_seeds.ContainsKey(key) || w.EntityManager.GetEntity(gid).Has(cid)
                        || w.ComponentManager.GetComponent(gid, cid) != null)
                    {
                        continue; // only fill empty slots; a live value is never replaced
                    }
                    IComponent c = ApplyAhead.Take(ops, i) ?? Deserialize(t, ops[i].Payload);
                    if (c == null) { continue; } // the op itself reports the failure
                    w.ComponentManager.AddComponent(gid, cid, c);
                    _seeds.Add(key, c);
                }
                catch (Exception ex) { Fault("seed", ex); }
            }
        }

        /// <summary>Empty the seeded slot so the op's Add looks new to the game.</summary>
        private static IComponent TakeSeed(World w, int gid, int cid)
        {
            IComponent c;
            long key = SeedKey(gid, cid);
            if (!_seeds.TryGetValue(key, out c)) { return null; }
            _seeds.Remove(key);
            Unseed(w, gid, cid);
            return c;
        }

        private static void Unseed(World w, int gid, int cid)
        {
            // A listener write the firewall lets through (whitelisted type, link upkeep) may
            // have replaced the seed. The game took the seed for a live value, so Has() is
            // still false: empty the slot either way, or the op's Add never sets it.
            if (w.ComponentManager.GetComponent(gid, cid) != null
                && !(w.EntityManager.IsAlive(gid) && w.EntityManager.GetEntity(gid).Has(cid)))
            {
                w.ComponentManager.RemoveComponent(gid, cid);
            }
        }

        private static void ClearSeeds(World w)
        {
            if (_seeds.Count == 0) { return; }
            foreach (KeyValuePair<long, IComponent> kv in _seeds)
            {
                try { Unseed(w, (int)(kv.Key >> 32), (int)kv.Key); }
                catch (Exception ex) { Fault("unseed", ex); }
            }
            _seeds.Clear();
        }

        /// <summary>One value of a tick that is not applied yet, or null when it has to be read at its turn.</summary>
        private static IComponent ReadAhead(DeltaOp op, HashSet<int> unsettled)
        {
            try
            {
                World w = ResolveWorld();
                Type t = _types.Resolve(op.ComponentType, WorldTypes(w));
                if (w == null || !TypeGate.Component(t, t != null && MirrorFirewall.IsTypeExcluded(t))) { return null; }
                _converter.Unsettled = unsettled;
                _converter.TooEarly = false;
                using (InFlightOp.Begin(InFlightOp.Kind.Set))
                {
                    IComponent c = Deserialize(t, op.Payload);
                    return _converter.TooEarly ? null : c;
                }
            }
            catch { return null; }
            finally { if (_converter != null) { _converter.Unsettled = null; } }
        }

        private static OpResult ApplyOp(World w, DeltaOp op, bool posLane, IComponent ready = null)
        {
            try
            {
                // T5.4: mark which op is in flight so the firewall can tell
                // the op's OWN terminal mutation (armed below) apart from
                // listener cascades. Kind covers the whole apply body; the
                // (entity,component) key arms only around the terminal call.
                InFlightOp.Kind kind;
                switch (op.Kind)
                {
                    case DeltaOpKind.CreateEntity: kind = InFlightOp.Kind.Create; break;
                    case DeltaOpKind.DeleteEntity: kind = InFlightOp.Kind.Delete; break;
                    case DeltaOpKind.SetComponent: kind = InFlightOp.Kind.Set; break;
                    case DeltaOpKind.RemoveComponent: kind = InFlightOp.Kind.Remove; break;
                    default: kind = InFlightOp.Kind.None; break;
                }
                using (InFlightOp.Begin(kind))
                {
                    switch (op.Kind)
                    {
                        case DeltaOpKind.CreateEntity:
                            return ApplyCreate(w, op);
                        case DeltaOpKind.DeleteEntity:
                            return ApplyDelete(w, op);
                        case DeltaOpKind.SetComponent:
                            return ApplySet(w, op, posLane, ready);
                        case DeltaOpKind.RemoveComponent:
                            return ApplyRemove(w, op);
                        case DeltaOpKind.TimelineFlags:
                            return ApplyFlags(w, op);
                        default:
                            FailedOps++;
                            return OpResult.Failed;
                    }
                }
            }
            catch (Exception ex)
            {
                FailedOps++;
                // The wrapper (EntityMutationException) only names the
                // mutation; the crashing listener lives in InnerException -
                // log its type + top frame so the next failure identifies
                // the system instead of the plumbing.
                Exception ie = ex.InnerException != null ? ex.InnerException : ex;
                string innerTop = null;
                try
                {
                    string st = ie.StackTrace;
                    if (st != null)
                    {
                        int nl = st.IndexOf('\n');
                        innerTop = (nl > 0 ? st.Substring(0, nl) : st).Trim();
                    }
                }
                catch { }
                FailLog("op-" + op.Kind, null,
                    "apply op " + op.Kind + " e=" + op.EntityId
                    + " t=" + (op.ComponentType ?? "-") + " threw "
                    + ex.GetType().Name + ": " + ex.Message
                    + (ie != ex ? " | inner " + ie.GetType().Name + ": " + ie.Message : string.Empty)
                    + (innerTop != null ? " | at " + innerTop : string.Empty));
                try
                {
                    // We only run ops while !IsMutationDelayed, so a true
                    // flag here means THIS op's mutation crash leaked it
                    // (World.MutateComponentOnEntity skips its Pop on a
                    // throw). An EntityMutationException can also escape
                    // with the flag intact when PopAndHandleMutationDelayStack
                    // itself threw after popping - the world still lands in
                    // _illegalState with the mutation half-applied. Both
                    // cases are corrupt - resync is the only honest
                    // recovery; a stuck mirror is worse.
                    if (w != null
                        && (w.IsMutationDelayed() || ex is EntityMutationException))
                    {
                        NoteStreamBroken("mutation crash (flagLeaked="
                            + (w.IsMutationDelayed() ? "1" : "0")
                            + " op=" + op.Kind + " e=" + op.EntityId + ")");
                    }
                }
                catch { }
                return OpResult.Failed;
            }
        }

        /// <summary>
        /// CreateEntity: ensure a live guest entity is bound to the host id.
        /// An already-live binding means an earlier op (or the baseline)
        /// produced the twin - keep it; the entity's component ops follow on
        /// the wire and write the real state.
        /// </summary>
        private static OpResult ApplyCreate(World w, DeltaOp op)
        {
            int gid;
            EntityIdMap.Result r = _map.Resolve(op.EntityId, forWrite: true, out gid);
            if (r == EntityIdMap.Result.Missing || gid < 0)
            {
                FailedOps++;
                FailLog("create-null", null, "apply create e=" + op.EntityId + " - placeholder factory failed");
                return OpResult.Failed;
            }
            AppliedCreates++;
            if (r == EntityIdMap.Result.Placeholder)
            {
                FailLog("ph", null, "apply: placeholder guest=" + gid
                    + " for host e=" + op.EntityId + " (no baseline twin)");
            }
            return OpResult.Applied;
        }

        /// <summary>
        /// DeleteEntity: resolve-only (a delete for a twin we never had is an
        /// idempotent no-op - T5.1 emits deletes it cannot classify). Tombstone
        /// the guest slot so a recycled host id can never re-claim it.
        /// </summary>
        private static OpResult ApplyDelete(World w, DeltaOp op)
        {
            int gid;
            EntityIdMap.Result r = _map.Resolve(op.EntityId, forWrite: false, out gid);
            if (r == EntityIdMap.Result.Missing || gid < 0)
            {
                _map.DeletedUnseen(op.EntityId);
                NoopOps++;
                return OpResult.Noop; // host deleted something the mirror never had, or no longer has
            }
            // Arm the entity-wildcard key (componentId=-1): the delete plus
            // any per-component removals it fans out into are the op's
            // direct effect; a listener mutating ANOTHER entity is a cascade.
            using (InFlightOp.Arm(gid, -1))
            {
                w.DeleteEntityImmediately(gid);
            }
            _map.Tombstone(op.EntityId, gid);
            AppliedDeletes++;
            return OpResult.Applied;
        }

        /// <summary>
        /// SetComponent: resolve type (world registry -> Type.GetType ->
        /// assembly scan), deserialize the payload with the session
        /// serializer (entity refs map through EntityIdMap), then
        /// entity.Add(component, componentId). Add passes the live component
        /// as `previous` to MutateComponentOnEntity, so an existing slot is
        /// replaced in place - no remove-then-add.
        /// </summary>
        private static OpResult ApplySet(World w, DeltaOp op, bool posLane, IComponent ready)
        {
            Type t = _types.Resolve(op.ComponentType, WorldTypes(w));
            if (!TypeGate.Component(t, t != null && MirrorFirewall.IsTypeExcluded(t)))
            {
                FailedOps++;
                FailLog("type", null, "apply set e=" + op.EntityId
                    + " - not a component type the game saves: " + (op.ComponentType ?? "<null>"));
                return OpResult.Failed;
            }
            int gid;
            EntityIdMap.Result r = _map.Resolve(op.EntityId, forWrite: !posLane, out gid);
            if (r == EntityIdMap.Result.Missing || gid < 0)
            {
                // posLane: never resurrect (a position for a dead twin is a
                // stale write, not a create). reliable lane: forWrite=true
                // already spawned a placeholder unless the factory itself
                // failed (then Missing).
                if (posLane) { NoopOps++; return OpResult.Noop; }
                FailedOps++;
                FailLog("set-noent", null, "apply set e=" + op.EntityId
                    + " t=" + op.ComponentType + " - no guest entity");
                return OpResult.Failed;
            }
            int cid;
            try { cid = w.ComponentManager.FindComponentId(t); }
            catch (Exception ex)
            {
                FailedOps++;
                FailLog("cid", ex, "apply set e=" + op.EntityId
                    + " t=" + op.ComponentType + " - FindComponentId threw");
                return OpResult.Failed;
            }
            // The object on the screen cannot travel: the host's value always arrives empty, right after the guest's
            // game made its own object from the Prototype. With the empty one in its place the entity loses its object,
            // and smoke, fire and everything else made during a battle never show.
            if (t == typeof(Common.Components.GameObjectComponent) && HasOwnObject(w, gid, cid)) { NoopOps++; return OpResult.Noop; }
            IComponent c = (posLane ? null : TakeSeed(w, gid, cid)) ?? ready ?? Deserialize(t, op.Payload);
            if (c == null)
            {
                FailedOps++;
                FailLog("deser", null, "apply set e=" + op.EntityId
                    + " t=" + op.ComponentType + " - payload failed deserialize");
                return OpResult.Failed;
            }
            if (Battle.BattleView.Ignore(t, gid) || Battle.BattleView.HostsDone(c)) { NoopOps++; return OpResult.Noop; }
            Entity e = w.EntityManager.GetEntity(gid);
            // The op's ONE direct ApplyComponentMutation is (gid, cid) -
            // consume-once, so even a listener re-mutating the same key
            // counts as a cascade. Everything else that fires inside Add
            // (listener subs, the delayed-mutation-stack drain) is a cascade.
            long perf = Perf.Now;
            using (InFlightOp.Arm(gid, cid))
            {
                e.Add(c, cid);
            }
            Perf.Add(Perf.Part.Put, perf);
            Perf.AddType(op.ComponentType, perf);
#if X2COOP_PROBES
            TimelineMeter.Work(t, perf);
            TimelineMeter.Taken(op);
#endif
            AppliedSets++;
            return OpResult.Applied;
        }

        /// <summary>
        /// TimelineFlags: some steps of the campaign's timeline have happened. They are switched off on the list the
        /// guest has, without an Add, as in the host's game: nothing on the guest listens or reads it. Flags for another
        /// list are refused; the world check then finds the difference at the host's next pause and sends the whole value.
        /// </summary>
        private static OpResult ApplyFlags(World w, DeltaOp op)
        {
            long perf = Perf.Now;
            Type t = _types.Resolve(op.ComponentType, WorldTypes(w));
            int gid = -1, cid;
            if (t == typeof(Xenonauts.Strategy.Components.TimelineComponent) && w.ComponentManager.Lookup.TypeToId.TryGetValue(t, out cid)
                && _map.Resolve(op.EntityId, forWrite: false, out gid) != EntityIdMap.Result.Missing && gid >= 0
                && w.EntityManager.GetEntity(gid).Has(cid)
                && w.ComponentManager.GetComponent(gid, cid) is Xenonauts.Strategy.Components.TimelineComponent line
                && InPlaceMark.TakeFlags(line, op.Payload))
            {
#if X2COOP_PROBES
                TimelineMeter.Work(t, perf);
                TimelineMeter.Taken(op);
#endif
                Perf.Add(Perf.Part.Put, perf);
                AppliedSets++;
                return OpResult.Applied;
            }
            FailedOps++;
            FailLog("flags", null, "apply set e=" + op.EntityId + " guest=" + gid + " t=" + (op.ComponentType ?? "-")
                + " - the timeline's flags do not fit the list here");
            return OpResult.Failed;
        }

        private static bool HasOwnObject(World w, int gid, int cid)
        {
            var own = w.EntityManager.GetEntity(gid).Has(cid) ? w.ComponentManager.GetComponent(gid, cid) as Common.Components.GameObjectComponent : null;
            return own != null && own.value != null;
        }

        /// <summary>
        /// RemoveComponent: the type must already be registered on the guest
        /// (an unregistered type cannot sit on any entity - resolve is kept
        /// side-effect-free so a remove never mints a component id). Missing
        /// entity/component = idempotent no-op.
        /// </summary>
        private static OpResult ApplyRemove(World w, DeltaOp op)
        {
            Type t = _types.Resolve(op.ComponentType, WorldTypes(w));
            if (t == null)
            {
                NoopOps++;
                FailLog("rm-type", null, "apply remove e=" + op.EntityId
                    + " - unresolvable type " + (op.ComponentType ?? "<null>"));
                return OpResult.Noop;
            }
            int cid;
            try
            {
                Dictionary<Type, int> lut = w.ComponentManager.Lookup.TypeToId;
                if (!lut.TryGetValue(t, out cid)) { NoopOps++; return OpResult.Noop; }
            }
            catch { NoopOps++; return OpResult.Noop; }
            int gid;
            EntityIdMap.Result r = _map.Resolve(op.EntityId, forWrite: false, out gid);
            if (r == EntityIdMap.Result.Missing || gid < 0)
            {
                NoopOps++;
                return OpResult.Noop;
            }
            Entity e = w.EntityManager.GetEntity(gid);
            if (!e.Has(cid) || Battle.BattleView.Ignore(t, gid)) { NoopOps++; return OpResult.Noop; }
            using (InFlightOp.Arm(gid, cid))
            {
                e.Remove(cid);
            }
            AppliedRemoves++;
            return OpResult.Applied;
        }

        // ------------------------------------------------------------------
        // serialization / world plumbing
        // ------------------------------------------------------------------

        /// <summary>
        /// Payload -> component instance with the session serializer. Empty
        /// payloads and any failure return null (the op drops + counts - the
        /// stream itself is not trustworthy enough to keep on a bad decode).
        /// </summary>
        private static IComponent Deserialize(Type t, byte[] payload)
        {
            if (_serializer == null || payload == null || payload.Length == 0)
            {
                return null;
            }
#if X2COOP_PROBES
            long line = Perf.Now;
#endif
            try
            {
                string json = Encoding.UTF8.GetString(payload);
                fsData data;
                long perf = Perf.Now;
                fsResult pr = fsJsonParser.Parse(json, out data);
                Perf.Add(Perf.Part.Parse, perf);
                if (pr.Failed || data == null) { return null; }
                perf = Perf.Now;
                string bad = _gate.CheckTree(data);
                Perf.Add(Perf.Part.Gate, perf);
                if (bad != null)
                {
                    FailLog("gate", null, "apply REFUSED payload t=" + t.FullName + " - " + bad);
                    return null;
                }
                object inst = null;
                perf = Perf.Now;
                fsResult r = _serializer.TryDeserialize(data, t, ref inst);
                Perf.Add(Perf.Part.Build, perf);
#if X2COOP_PROBES
                TimelineMeter.Work(t, line);
#endif
                if (r.Failed || inst == null) { return null; }
                return inst as IComponent;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>World's registered component types (resolver merge source).</summary>
        private static IEnumerable<Type> WorldTypes(World w)
        {
            try
            {
                Artitas.ComponentLookup lut = w != null ? w.ComponentManager.Lookup : null;
                return lut != null ? lut.IdToType : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Bind the map + serializer + converter + resolver to a fresh mirror
        /// world. Called lazily on the first Active drain and on every rebind.
        /// </summary>
        private static void EnsureBound(World w)
        {
            if (_map != null && _serializer != null) { return; }
            try
            {
                var map = new EntityIdMap(
                    id => SafeIsAlive(w, id),
                    () => w.CreateEntity().ID);
                fsSerializer ser = Common.Serialization.CommonSerializationSystem
                    .SetupSerializer(new fsSerializer(), world: null);
                var conv = new MappingEntityConverter(map, w);
                ser.AddConverter(conv);
                var resolver = new ComponentTypeResolver();
                resolver.MergeWorldTypes(WorldTypes(w));
                _map = map;
                _converter = conv;
                _serializer = ser;
                _types = resolver;
                Log.Info("apply: bound world=" + WorldTag(w)
                    + " types=" + resolver.CachedCount);
            }
            catch (Exception ex)
            {
                _map = null;
                _converter = null;
                _serializer = null;
                Fault("bind", ex);
            }
        }

        private static bool SafeIsAlive(World w, int id)
        {
            try { return w != null && !w.Disposed && w.EntityManager.IsAlive(id); }
            catch { return false; }
        }

        /// <summary>
        /// Rebind bookkeeping: swap world ref, drop stale bindings + the pos
        /// coalescer, and trim the pending queue to post-snapshot seqs.
        /// Deltas buffered mid-load with seq &gt; <see cref="_baselineSeq"/>
        /// carry state the fresh world lacks - they must survive the rebind
        /// and drain after activation (previously cleared wholesale, a
        /// silent ops loss on every resync).
        /// </summary>
        private static void Rebind(World w)
        {
            int dropped = TrimPendingToBaseline();
            int stalePos = _pos.PendingCount;
            bool hadBinding = _map != null || _poisoned;
            ApplyAhead.Clear(); // what it read belongs to the old world
            _pos.Clear();
            _map = null;
            _converter = null;
            try { _serializer?.Dispose(); }   // disposes our MappingEntityConverter too
            catch { }
            _serializer = null;
            _types = null;
            _baselineCaptured = false;
            _groupLeft = 0;
            _seedsArmed = false;
            _seeds.Clear(); // they lived in the old world
            _lastAppliedSeq = _baselineSeq; // the snapshot already covers <= baselineSeq
            _poisoned = false;
            _poisonDetail = null;
            _poisonNudge.Reset();
            _delayedSinceMs = 0;
            _world = w != null ? new WeakReference<World>(w) : null;
            if (hadBinding || dropped > 0 || stalePos > 0)
            {
                Log.Info("apply: rebind world=" + WorldTag(w)
                    + (dropped > 0 || stalePos > 0
                        ? " dropped pend=" + dropped + " pos=" + stalePos
                        : string.Empty)
                    + " (new baseline supersedes the stream)");
            }
        }

        /// <summary>
        /// Drop pending msgs already inside the accepted baseline
        /// (seq &lt;= <see cref="_baselineSeq"/>). Post-snapshot deltas
        /// (seq &gt;) still carry state the new world lacks. Returns the
        /// dropped count.
        /// </summary>
        private static int TrimPendingToBaseline()
        {
            int dropped = 0;
            int n = _pending.Count;
            for (int i = 0; i < n; i++)
            {
                StateDeltaMsg m = _pending.Dequeue();
                if (m != null && m.Seq <= _baselineSeq) { dropped++; }
                else if (m != null) { _pending.Enqueue(m); }
            }
            return dropped;
        }

        private static World ResolveWorld()
        {
            try
            {
                WeakReference<World> wr = _world;
                World w;
                if (wr != null && wr.TryGetTarget(out w) && w != null && !w.Disposed)
                {
                    return w;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Drop the queues without unbinding (poisoned stream).</summary>
        private static void DropPending()
        {
            if (_pending.Count > 0)
            {
                DroppedPoisoned += _pending.Count;
                ApplyAhead.Clear();
                _pending.Clear();
            }
            if (_pos.PendingCount > 0)
            {
                DroppedPoisoned += _pos.PendingCount;
                _pos.Clear();
            }
        }

        /// <summary>
        /// Holding pattern while no Active mirror exists (stream in flight /
        /// detached): deltas keep queueing until the cap trips - then the
        /// backlog is declared lost and the stream poisons into a resync.
        /// </summary>
        private static void HoldCheck()
        {
            int cap = DebugSettings.GetInt("applyPendingCap", DefaultPendingCap);
            if (cap < 64) { cap = 64; }
            if (_pending.Count <= cap) { return; }
            PendingOverflows++;
            NoteStreamBroken("pending overflow msgs=" + _pending.Count
                + " cap=" + cap + " (stream stuck without an active mirror)");
        }

        // ------------------------------------------------------------------
        // stats + resets + helpers
        // ------------------------------------------------------------------

        private static void PumpStats()
        {
            int ms = DebugSettings.GetInt("applyStatsMs", Log.StatsMs);
            if (ms <= 0)
            {
                if (_statsWatch.IsRunning) { _statsWatch.Reset(); }
                return;
            }
            if (!_statsWatch.IsRunning) { _statsWatch.Restart(); return; }
            if (_statsWatch.ElapsedMilliseconds < ms) { return; }
            _statsWatch.Restart();
            if (_winDeltas == 0 && _winOps == 0 && _winPosMsgs == 0
                && _winFail == 0 && _winNoop == 0)
            {
                return;
            }
            Log.Info("apply-stats ops=" + _winOps
                + " deltas=" + _winDeltas
                + " pos=" + _winPosOps
                + " noop=" + _winNoop
                + " fail=" + _winFail
                + " ph=" + (_map != null ? _map.PlaceholderCreates : 0)
                + " map=" + (_map != null ? _map.Count : 0)
                + " pend=" + _pending.Count
                + (_poisoned ? " POISONED" : string.Empty));
            _winOps = _winDeltas = _winPosOps = _winPosMsgs = _winFail = _winNoop = 0;
        }

        private static bool LogEach()
        {
            return DebugSettings.GetInt("applyLogEach", Log.EachMessage) != 0;
        }

        private static long LatencyMs(long hostSendTicks)
        {
            if (hostSendTicks <= 0) { return -1; }
            return (DateTime.UtcNow.Ticks - hostSendTicks) / TimeSpan.TicksPerMillisecond;
        }

        /// <summary>Once-per-tag exception logger (fail-open pattern, no spam).</summary>
        private static void Fault(string tag, Exception ex)
        {
            Faults++;
            if (_faultLogged.Add(tag))
            {
                Log.Exception("apply " + tag, ex);
            }
        }

        /// <summary>Limited WARN lines per tag (first MaxFailLogs), counted always.</summary>
        private static void FailLog(string tag, Exception ex, string message)
        {
            int n;
            _failLogged.TryGetValue(tag, out n);
            if (n < MaxFailLogs)
            {
                _failLogged[tag] = n + 1;
                if (ex != null) { Log.Warn(message + " (" + ex.GetType().Name + ": " + ex.Message + ")"); }
                else { Log.Warn(message); }
            }
        }

        private static string WorldTag(World w)
        {
            try { return w != null ? w.GetHashCode().ToString() : "null"; }
            catch { return "?"; }
        }

        /// <summary>
        /// Session end / teardown / off-mode lazy reset: drop the queues,
        /// world binding (map, serializer, converter, resolver), poison
        /// latch, counters, and the T4.1 scope flag. Called from
        /// SaveReceiver.Reset, Teardown, and the Off-mode guard in Tick.
        /// </summary>
        public static void Reset()
        {
            bool had = _map != null || _pending.Count > 0 || _poisoned
                || AppliedDeltas != 0 || InScope;
            InScope = false;
            InFlightOp.Reset();
            ApplyAhead.Clear();
            _pending.Clear();
            _pos.Reset();
            _world = null;
            _map = null;
            _converter = null;
            try { _serializer?.Dispose(); }
            catch { }
            _serializer = null;
            _types = null;
            _baselineCaptured = false;
            _groupLeft = 0;
            _seedsArmed = false;
            _seeds.Clear();
            _poisoned = false;
            _poisonDetail = null;
            _poisonNudge.Reset();
            _hostLeft = false;
            _leftNudge.Reset();
            _delayedSinceMs = 0;
            _statsWatch.Reset();
            _faultLogged.Clear();
            _failLogged.Clear();
            _lastAppliedSeq = 0;
            _baselineSeq = 0;
            AppliedDeltas = AppliedOps = AppliedCreates = AppliedDeletes = 0;
            AppliedRemoves = AppliedSets = PosMsgs = PosOpsApplied = 0;
            NoopOps = FailedOps = DroppedPoisoned = DeferredFrames = 0;
            PendingOverflows = Faults = 0;
            _winOps = _winDeltas = _winPosOps = _winPosMsgs = _winFail = _winNoop = 0;
            if (had)
            {
                Log.Info("apply: reset");
            }
        }

        private static void LazyReset(string why)
        {
            if (_map == null && _pending.Count == 0 && !_poisoned
                && AppliedDeltas == 0 && !InScope)
            {
                return; // nothing held - stay silent
            }
            Log.Info("apply: lazy reset (" + why + ")");
            Reset();
        }
    }
}
