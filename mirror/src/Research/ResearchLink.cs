using System;
using System.Collections.Generic;
using Artitas;
using Chungus.Coop.Game.StrategyCommands.GuestResearch;
using Common.Components;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.Strategy.Components;

namespace X2Coop.Research
{
    /// <summary>
    /// Guest research orders, from the panel to the host's research queue. Off until the host
    /// ticks the box in F6. The guest never edits its own queue: it asks (ResearchGuest), the
    /// host's gate decides (ResearchHost, ProjectQueueAuthority), and the change comes back
    /// through the mirror. The pattern for other guest orders:
    ///   1. the host publishes a list with an epoch and a revision, and a fresh one after every
    ///      answer, after a resync and when a watched component changes;
    ///   2. the guest names something on that list and quotes the revision it saw;
    ///   3. the host checks everything again, writes, reads back, answers.
    /// </summary>
    internal static class ResearchLink
    {
        private static Runtime.Runner _runner;

        // ---- host ----
        private static World _world;
        private static Guid _session, _epoch;
        private static ProjectQueueAuthority _authority;
        private static ResearchHost _gate;
        private static OrderBudget _budget;
        private static readonly Dictionary<int, string> _names = new Dictionary<int, string>();
        private static long _sentRevision;
        private static float _nextScan;
        private static bool _failed;
        private static int _overBudget;
        private static string _blocked;
        private static bool? _allowed;
        private static bool _told; // this guest has a list with projects: switching off must reach it, also after a battle

        /// <summary>
        /// The host's box in F6. Lasts until the game closes, never saved.
        /// -x2coop.guestResearch=1 only changes how it starts.
        /// </summary>
        internal static bool HostAllows
        {
            get { return _allowed ?? DebugSettings.GetInt("guestResearch", UI.Permissions.Start) != 0; }
            set
            {
                if (value == HostAllows) { return; }
                _allowed = value;
                _nextScan = 0f;
                if (_authority != null) { _authority.Invalidate(); }
                Log.Info("research: guest orders " + (value ? "allowed" : "not allowed"));
            }
        }

        /// <summary>What the guest last did, for the host's panel.</summary>
        internal static string HostText { get; private set; }

        /// <summary>Main thread, every frame, either role.</summary>
        internal static void Tick(Runtime.Runner runner, float now)
        {
            _runner = runner;
            NetTransport t = runner.Transport;
            NetTransport.Role role = t != null ? t.CurrentRole : NetTransport.Role.None;
            if (role == NetTransport.Role.Host) { HostTick(now); return; }
            Request again;
            if (role == NetTransport.Role.Guest && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active
                && _guest.TryResend(now, out again))
            {
                Log.Info("research: no answer, sending seq=" + again.Sequence + " again");
                SendOrder(Wire.Encode(again));
            }
        }

        private static void HostTick(float now)
        {
            int peer = Session.SessionHost.GuestPeerId;
            if (peer < 0 || _failed) { return; }
            // Joining or resyncing: whatever the guest had, it gets a fresh list afterwards.
            if (Mirror.MirrorState.HostJoinFreeze) { _sentRevision = 0; return; }
            if (now < _nextScan || Replication.DeltaSender.PosSent == 0) { return; }
            _nextScan = now + 1f;
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null) { Drop(); return; }
            if (_gate == null && !HostAllows && !_told) { return; }
            try
            {
                if (_gate == null || !ReferenceEquals(w, _world) || _runner.SessionId != _session) { Bind(w); }
                Publish(peer);
            }
            catch (NotSupportedException ex) { _failed = true; Log.Exception("research unavailable", ex); }
            catch (Exception ex) { Drop(); Log.Exception("research tick", ex); }
        }

        private static bool Ready()
        {
            return _world != null && ReferenceEquals(_world, Session.ScreenGuard.StrategyWorld)
                && !Mirror.MirrorState.HostJoinFreeze && Session.SessionHost.GuestPeerId >= 0
                && _runner != null && _runner.SessionId == _session && !_hostDeciding;
        }

        // Set only while an order is handled: lists still go out while the host reads a box.
        private static bool _hostDeciding;

        private static void Bind(World w)
        {
            Drop();
            _world = w;
            _session = _runner.SessionId;
            _budget = _budget ?? new OrderBudget();
            _epoch = Guid.NewGuid();
            _authority = ProjectQueueAuthority.Open(w, _epoch, Ready, () => HostAllows);
            _gate = new ResearchHost(_epoch, _authority);
            Log.Info("research: host gate open");
        }

        private static void Drop()
        {
            _world = null;
            _authority = null;
            _gate = null;
            _names.Clear();
            _sentRevision = 0;
        }

        private static void Publish(int peer)
        {
            View v = _authority.Inspect(0);
            if (_blocked != _authority.Blocked)
            {
                _blocked = _authority.Blocked;
                if (_blocked != null) { Log.Info("research: no list for the guest (" + _blocked + ")"); }
            }
            if (!v.Ready || v.Revision == _sentRevision) { return; }
            var keys = new List<int>();
            var names = new List<string>();
            var ids = new List<int>();
            foreach (KeyValuePair<int, Entity> p in _authority.Catalog())
            {
                if (keys.Count >= WireLimits.MaxResearchProjects) { break; }
                string name = p.Value.HasName() ? p.Value.Name().value : null;
                if (string.IsNullOrEmpty(name)) { name = "Project " + p.Key; }
                if (name.Length > 60) { name = name.Substring(0, 60); }
                keys.Add(p.Key);
                names.Add(name);
                ids.Add(p.Value.ID);
                _names[p.Key] = name;
            }
            // Switched off: the same message with no projects, which closes the guest's list.
            var msg = new ResearchViewMsg
            {
                SessionId = _session, Epoch = _epoch, Revision = v.Revision, LastSequence = _gate.LastSequence,
                Active = keys.Count > 0 ? v.Active : 0, Keys = keys.ToArray(), Names = names.ToArray(), Ids = ids.ToArray(),
            };
            if (!Send(peer, msg)) { return; }
            _sentRevision = v.Revision;
            _told = keys.Count > 0;
            Log.Info("research: view sent revision=" + v.Revision + " active=" + msg.Active + " projects=" + keys.Count);
        }

        internal static void OnOrder(int peer, ResearchOrderMsg msg)
        {
            if (_gate == null || peer != Session.SessionHost.GuestPeerId || msg.SessionId != _session) { return; }
            float now = Time.realtimeSinceStartup;
            if (!_budget.Take(now))
            {
                if (_overBudget++ % 50 == 0) { Log.Warn("research: too many orders, dropped=" + _overBudget); }
                return;
            }
            Request asked;
            if (!Wire.TryRequest(msg.Data, out asked)) { return; } // malformed: no answer
#if X2COOP_PROBES
            if (ResearchProbe.LoseOrder(asked.Sequence)) { return; }
#endif
            byte[] reply;
            Receipt r;
            // The host's own "cancel this research?" box starts his project without looking at the queue again.
            _hostDeciding = Ready() && Session.HostHands.Deciding(_world);
            try { if (!_gate.TryHandle(true, msg.Data, out reply)) { return; } }
            finally { _hostDeciding = false; }
            Wire.TryReceipt(reply, out r);
            string name;
            if (!_names.TryGetValue(asked.Target, out name)) { name = "an unknown project"; }
            Log.Info("research: order seq=" + r.Sequence + " \"" + name + "\" -> " + r.Code + " revision=" + r.Revision);
            if (r.Code == Decision.Applied) { HostText = "Guest chose " + name + "."; }
            if (r.Code == Decision.Indeterminate)
            {
                // Unknown outcome: a new gate and epoch read the queue afresh before any other order.
                Log.Warn("research: queue change not confirmed (" + _authority.Blocked + ")");
                Drop();
            }
            // Every answer is followed by a fresh list, a moment later so that the game's own
            // follow-up changes are already in it.
            _sentRevision = 0;
            _nextScan = now + 0.25f;
#if X2COOP_PROBES
            if (ResearchProbe.LoseReceipt(r.Sequence)) { return; }
#endif
            Send(peer, new ResearchReceiptMsg { SessionId = _session, Data = reply });
        }

        /// <summary>
        /// ReplicationSource reports every changed component. A change that is undone before the
        /// next scan looks like no change, but an order made from the old list must still be refused.
        /// </summary>
        internal static void NoteChange(Type type, int entityId)
        {
            if (_authority == null || (type != typeof(ProjectQueueComponent) && type != typeof(UnlockedStateMachineComponent))
                || !_authority.Watches(entityId)) { return; }
            _authority.Invalidate();
        }

        // ---- guest ----
        private static ResearchGuest _guest = new ResearchGuest();

        /// <summary>The host's list, or null while the host does not offer one.</summary>
        internal static ResearchViewMsg GuestView
        {
            get { return _guest.View != null && _guest.View.Keys.Length > 0 ? _guest.View : null; }
        }

        internal static string GuestText { get { return _guest.Text; } }
        internal static bool Waiting { get { return _guest.Waiting; } }

        internal static void OnView(ResearchViewMsg v) { _guest.OnView(v); }

        internal static void OnReceipt(ResearchReceiptMsg msg)
        {
            Receipt r;
            if (!Wire.TryReceipt(msg.Data, out r)) { return; }
            bool ours = _guest.OnReceipt(r);
            Log.Info("research: receipt seq=" + r.Sequence + " " + r.Code + " revision=" + r.Revision + (ours ? "" : " (not waiting for it)"));
        }

        /// <summary>Guest asks the host to research this project now.</summary>
        internal static void Order(int key)
        {
            Request r;
            if (Session.SessionClient.HostBusy) { _guest.Say(Session.SessionClient.HostBusyText); return; }
            if (_runner == null || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active
                || !_guest.TryOrder(key, Time.realtimeSinceStartup, out r)) { return; }
            Log.Info("research: ordered key=" + key + " seq=" + r.Sequence);
            SendOrder(Wire.Encode(r)); // if this fails, TryResend covers it
        }

        internal static void SendOrder(byte[] data)
        {
            if (_runner == null || _runner.Transport == null) { return; }
            Send(_runner.Transport.ServerPeerId, new ResearchOrderMsg { SessionId = _runner.SessionId, Data = data });
        }

        // ---- both ----
        private static bool Send(int peer, NetMessage msg)
        {
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && _runner != null && _runner.Transport != null
                && _runner.Transport.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        /// <summary>The session ended, on either side. The host's box stays as it is.</summary>
        internal static void Reset()
        {
            _told = false;
            Drop();
            _failed = false;
            _budget = null;
            HostText = null;
            _guest = new ResearchGuest();
        }
    }
}
