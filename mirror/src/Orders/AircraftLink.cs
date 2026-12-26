// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.DataStructures;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.Utils;
using States = Xenonauts.Strategy.Components.AircraftStateMachineComponent.States;

namespace X2Coop.Orders
{
    /// <summary>
    /// Lets the guest ask the host to launch aircraft, send a flying squadron somewhere else and
    /// call it home. Off unless the host allows it (F6 panel, or -x2coop.guestAircraft=1).
    /// The guest only ever names keys from the host's list. The host checks each order with the
    /// game's own launch check and carries it out with the calls the game's own buttons make;
    /// the guest sees the result through the mirror. A squadron that is on its way home because
    /// the host (or low fuel) sent it there cannot be turned around by the guest.
    /// This file is the host side and the wiring; AircraftGuest.cs is the guest side.
    /// </summary>
    internal static class AircraftLink
    {
        private sealed class Entry
        {
            public int Key;
            public Entity E;
            public string Stamp;       // what an order depends on: a change makes older orders stale
            public long ChangedAt;
            public bool Seen;
            public ReturnToBaseMission GuestRecall; // the flight home the guest asked for; the host's own is another one
            public AircraftItem Item;
        }

        private const float Burst = 4f, OrdersPerSecond = 1f;

        private static Runtime.Runner _runner;
        private static World _world;
        private static Guid _session, _epoch;
        private static int _peer = -1, _nextKey;
        private static long _revision, _lastSequence;
        private static readonly Dictionary<int, Entry> ByEntity = new Dictionary<int, Entry>();
        private static readonly Dictionary<int, Entry> ByKey = new Dictionary<int, Entry>();
        private static byte[] _lastOrder;
        private static AircraftReceiptMsg _lastReceipt;
        private static float _nextScan, _tokens, _tokensAt, _nextLimitLog;
        private static bool _publish, _told;

        /// <summary>Host switch, off by default. Lasts until the game closes.</summary>
        internal static bool HostAllows { get; private set; }

        /// <summary>Host: the last thing the guest did, for the panel.</summary>
        internal static string HostText { get; private set; }

        internal static Runtime.Runner Runner { get { return _runner; } }

        internal static void Attach(Runtime.Runner runner)
        {
            if (ReferenceEquals(_runner, runner)) { return; }
            _runner = runner;
            Drop();
            AircraftGuest.Reset();
            HostAllows = DebugSettings.GetInt("guestAircraft", UI.Permissions.Start) != 0;
            runner.MessageDecoded += OnMessage;
            UI.CoopPanel.AddSection("Aircraft", AircraftGuest.PanelVisible, AircraftGuest.DrawPanel);
        }

        internal static void Allow(bool on)
        {
            if (HostAllows == on) { return; }
            HostAllows = on;
            _publish = true;
            _nextScan = 0f;
            Log.Info("aircraft: guest orders " + (on ? "allowed" : "not allowed"));
        }

        private static NetTransport.Role Role
        {
            get { return _runner != null && _runner.Transport != null ? _runner.Transport.CurrentRole : NetTransport.Role.None; }
        }

        private static void OnMessage(int peer, NetMessage msg)
        {
            if (Role == NetTransport.Role.Host)
            {
                if (msg is AircraftOrderMsg order && peer == Session.SessionHost.GuestPeerId) { OnOrder(peer, order); }
            }
            else if (Role == NetTransport.Role.Guest)
            {
                if (msg is AircraftViewMsg view) { AircraftGuest.OnView(view); }
                else if (msg is AircraftReceiptMsg receipt) { AircraftGuest.OnReceipt(receipt); }
            }
        }

        /// <summary>Main thread, every frame, both roles.</summary>
        internal static void Tick(float now)
        {
            if (Role == NetTransport.Role.Host) { HostTick(now); }
            else { AircraftGuest.Tick(now); }
#if X2COOP_PROBES
            AircraftProbe.Tick(now);
#endif
        }

        internal static bool Send(int peer, NetMessage msg)
        {
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && _runner != null && _runner.Transport != null
                && _runner.Transport.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        // ------------------------------------------------------------------
        // host: the list
        // ------------------------------------------------------------------

        /// <summary>The guest is mirroring this very world and nobody is loading.</summary>
        private static bool Ready()
        {
            return _world != null && ReferenceEquals(_world, Session.ScreenGuard.StrategyWorld)
                && !Mirror.MirrorState.HostJoinFreeze && _peer >= 0 && _peer == Session.SessionHost.GuestPeerId
                && _runner.SessionId == _session && Replication.DeltaSender.PosSent != 0;
        }

        private static void HostTick(float now)
        {
            if (now < _nextScan) { return; }
            _nextScan = now + 1f;
            int peer = Session.SessionHost.GuestPeerId;
            World w = Session.ScreenGuard.StrategyWorld;
            if (peer < 0 || w == null || Mirror.MirrorState.HostJoinFreeze || Replication.DeltaSender.PosSent == 0
                || !Session.HostMapReady.Ready) { return; } // on a map's first frames the game has no list of squadrons yet
            if (!HostAllows && !_told) { return; } // never offered: the guest hears nothing
            if (!ReferenceEquals(w, _world) || peer != _peer || _runner.SessionId != _session)
            {
                Drop();
                _world = w;
                _peer = peer;
                _session = _runner.SessionId;
                _epoch = Guid.NewGuid();
                _nextKey = new System.Random().Next(1000, 1000000);
                _publish = true;
                Log.Info("aircraft: list open for the guest");
            }
            try
            {
                if (HostAllows && Scan(w)) { _publish = true; }
                if (_publish) { Publish(); }
            }
            catch (Exception ex)
            {
                Drop();
                _nextScan = now + 10f;
                Log.Exception("aircraft list", ex);
            }
        }

        private static void Drop()
        {
            _world = null;
            _peer = -1;
            _session = _epoch = Guid.Empty;
            _revision = _lastSequence = 0;
            ByEntity.Clear();
            ByKey.Clear();
            _lastOrder = null;
            _lastReceipt = null;
            _tokens = Burst;
            _publish = false;
            _told = false;
            HostText = null;
        }

        private static void Publish()
        {
            var msg = new AircraftViewMsg
            {
                SessionId = _session, Epoch = _epoch, Open = HostAllows, Revision = _revision, LastSequence = _lastSequence,
                Items = HostAllows
                    ? ByKey.Values.OrderBy(e => e.Item.Kind).ThenBy(e => e.Key).Take(AircraftViewMsg.MaxItems).Select(e => e.Item).ToArray()
                    : new AircraftItem[0],
            };
            if (!Send(_peer, msg)) { return; }
            _publish = false;
            _told = HostAllows;
        }

        /// <summary>Reads the world into the list. True when anything the guest sees has changed.</summary>
        private static bool Scan(World w)
        {
            foreach (Entry e in ByEntity.Values) { e.Seen = false; }
            long next = _revision + 1;
            bool changed = false;

            var aircraft = w.GetSystem<XenonautAircraftSystem>();
            foreach (Entity a in aircraft.GetXenonautAircraft())
            {
                if (!a.IsAlive() || !a.HasHomeBase() || !a.HasAircraftStateMachine()) { continue; }
                bool ready = a.IsInAircraftStateMachine(States.Grounded);
                Entity home = a.HomeBase().Value;
                string at = home != null && home.HasName() ? ", " + home.Name().value : string.Empty;
                changed |= Note(next, a, AircraftKind.Aircraft, ready, ready ? "1" : "0", aircraft.GetLaunchAircraftStatus(a) + ", fuel " + Fuel(a) + "%" + at);
            }
            foreach (Entity s in w.GetSystem<XenonautSquadronSystem>().GetSquadrons())
            {
                if (!s.IsAlive() || !s.HasSquadronMembers() || !s.SquadronMembers().Any()) { continue; }
                bool home = s.IsOnMission<ReturnToBaseMission>();
                string goal = home ? "returning to base"
                    : s.HasGoal() && s.Goal().Value != null && s.Goal().Value.HasName() ? "heading for " + s.Goal().Value.Name().value : "on patrol";
                int fuel = s.SquadronMembers().Min(m => Fuel(m));
                changed |= Note(next, s, AircraftKind.Squadron, true, home ? "home" : "out", goal + ", fuel " + fuel + "%");
                if (!home) { ByEntity[s.ID].GuestRecall = null; }
            }
            // One list per world, kept by the game. Registering a new one each time would add another for ever.
            foreach (Entity t in w.FindOrRegisterFamily("X2Coop aircraft targets", () => new Family(StrategyArchetypes.OnGeoscapeVisually)))
            {
                AircraftKind kind;
                if (!IsTarget(t, out kind)) { continue; }
                changed |= Note(next, t, kind, true, string.Empty, string.Empty);
            }

            foreach (Entry gone in ByEntity.Values.Where(e => !e.Seen).ToList())
            {
                ByEntity.Remove(gone.E.ID);
                ByKey.Remove(gone.Key);
                changed = true;
            }
            if (changed) { _revision = next; }
            return changed;
        }

        private static bool Note(long revision, Entity e, AircraftKind kind, bool canOrder, string state, string status)
        {
            string name = Clip(e.HasName() ? e.Name().value : null);
            string stamp = (byte)kind + "|" + state + "|" + name;
            Entry x;
            if (!ByEntity.TryGetValue(e.ID, out x))
            {
                x = new Entry { Key = _nextKey++ };
                ByEntity.Add(e.ID, x);
                ByKey.Add(x.Key, x);
            }
            x.E = e;
            x.Seen = true;
            if (x.Stamp != stamp) { x.Stamp = stamp; x.ChangedAt = revision; }
            var item = new AircraftItem { Key = x.Key, Kind = kind, CanOrder = canOrder, Name = name, Status = status.Length == 0 ? status : Clip(status), Id = e.ID };
            bool changed = item.Name != x.Item.Name || item.Status != x.Item.Status || item.Kind != x.Item.Kind || item.CanOrder != x.Item.CanOrder;
            x.Item = item;
            return changed;
        }

        /// <summary>What the game lets the player click on the map, minus bases and Xenonaut squadrons.</summary>
        private static bool IsTarget(Entity t, out AircraftKind kind)
        {
            kind = 0;
            if (!t.IsAlive() || !t.HasName() || !t.Visible() || !t.Interactive()) { return false; }
            if (StrategyAircraftArchetypes.AlienSquadron.Accepts(t)) { kind = AircraftKind.Ufo; return true; }
            if (!StrategyArchetypes.InitializedActivity.Accepts(t)) { return false; }
            Entity mission = t.ActivityController().Value;
            if (mission == null || !mission.HasMission() || !mission.Mission().Is<IMissionWithCreateGCMissionContext>()) { return false; }
            // Without a map icon of its own the game would start the ground battle at once, not a flight.
            if (mission.Mission().DefinitionIs<AlienGroundMissionDefinition>()
                && !mission.Mission().TryGetActivity(StrategyConstants.ACTIVITY_KEY_GEOSCAPE_ICON).IsSet) { return false; }
            kind = AircraftKind.Site;
            return true;
        }

        private static int Fuel(Entity a)
        {
            return a.HasFuel() && a.Fuel().Maximum > 0f ? (int)(a.Fuel().Value / a.Fuel().Maximum * 20f) * 5 : 0; // steps of 5
        }

        private static string Clip(string s)
        {
            if (string.IsNullOrEmpty(s)) { return "?"; }
            s = s.Replace('\r', ' ').Replace('\n', ' ');
            return s.Length > 80 ? s.Substring(0, 80) : s;
        }

        // ------------------------------------------------------------------
        // host: one order
        // ------------------------------------------------------------------

        private static void OnOrder(int peer, AircraftOrderMsg m)
        {
            float now = Time.realtimeSinceStartup;
            _tokens = Mathf.Min(Burst, _tokens + (now - _tokensAt) * OrdersPerSecond);
            _tokensAt = now;
            if (_tokens < 1f)
            {
                // No answer: the guest's own code never gets here, it waits for each receipt.
                if (now >= _nextLimitLog) { _nextLimitLog = now + 5f; Log.Warn("aircraft: orders arrive too fast, ignored"); }
                return;
            }
            _tokens -= 1f;

            byte[] raw = MsgCodec.Encode(m);
            if (_lastReceipt != null && m.Epoch == _epoch && m.Sequence == _lastSequence && raw != null && raw.SequenceEqual(_lastOrder))
            {
                Log.Info("aircraft: order seq=" + m.Sequence + " repeated, same answer sent");
                Send(peer, _lastReceipt);
                return;
            }

            string text = string.Empty;
            AircraftAnswer answer;
            bool used = false;
            if (!HostAllows) { answer = AircraftAnswer.Closed; }
            else if (!Ready()) { answer = AircraftAnswer.Busy; }
            else if (m.Epoch != _epoch) { answer = AircraftAnswer.Changed; }
            else if (m.Sequence != _lastSequence + 1) { answer = AircraftAnswer.BadSequence; }
            else
            {
                used = true;
                _lastSequence = m.Sequence;
                try { answer = Carry(_world, m, out text); }
                catch (Exception ex)
                {
                    Log.Exception("aircraft order", ex);
                    answer = AircraftAnswer.Failed;
                }
            }
            var receipt = new AircraftReceiptMsg
            {
                SessionId = _runner.SessionId, Epoch = m.Epoch, Sequence = m.Sequence, LastSequence = _lastSequence,
                Answer = answer, Text = text.Length == 0 ? text : Clip(text),
            };
            Log.Info("aircraft: order " + m.Action + " seq=" + m.Sequence + " -> " + answer + (text.Length == 0 ? string.Empty : " (" + Clip(text) + ")"));
            Send(peer, receipt);
            if (used)
            {
                _lastOrder = raw;
                _lastReceipt = receipt;
                _publish = true;
                _nextScan = 0f; // show the result at once
            }
        }

        private static AircraftAnswer Carry(World w, AircraftOrderMsg m, out string text)
        {
            text = string.Empty;
            // The player may be deciding about these very aircraft. Their window comes first.
            if (Session.MapClock.Shows(w, StrategyUIStates.Modal)) { return AircraftAnswer.Busy; }
            // Going home and patrolling go on: a box left open must not cost a squadron its fuel.
            if ((m.Action == AircraftAction.Launch || m.Action == AircraftAction.Redirect) && Session.HostHands.Deciding(w)) { return AircraftAnswer.Busy; }
            Scan(w);

            Entry target = null;
            if (m.Action == AircraftAction.Launch || m.Action == AircraftAction.Redirect)
            {
                if (m.Target != 0)
                {
                    if (!Current(m.Target, m.Revision, out target)) { return AircraftAnswer.Changed; }
                    if (target.Item.Kind != AircraftKind.Ufo && target.Item.Kind != AircraftKind.Site) { return AircraftAnswer.Refused; }
                }
                else if (!OnMap(Point(m))) { text = "That point is not on the map."; return AircraftAnswer.Refused; }
            }
            return m.Action == AircraftAction.Launch ? Launch(w, m, target, out text) : Command(w, m, target, out text);
        }

        private static AircraftAnswer Launch(World w, AircraftOrderMsg m, Entry target, out string text)
        {
            text = string.Empty;
            var planes = new List<Entity>();
            foreach (int key in m.Units)
            {
                Entry a;
                if (!Current(key, m.Revision, out a)) { return AircraftAnswer.Changed; }
                if (a.Item.Kind != AircraftKind.Aircraft || planes.Contains(a.E)) { return AircraftAnswer.Refused; }
                // The game's check would let a flying aircraft leave its squadron; that is the host's business.
                if (!a.Item.CanOrder) { text = a.Item.Name + ": " + a.Item.Status; return AircraftAnswer.Refused; }
                planes.Add(a.E);
            }
            if (HostHasThem(w, planes)) { return AircraftAnswer.Busy; }
            // The check only looks at the target when it is a mission, so a map point can be checked
            // against the home base and nothing is created for an order that is refused.
            Result can = AlienGroundMission.OnCanLaunch(planes, target != null ? target.E : planes[0].HomeBase().Value);
            if (can.Failed) { text = can.FormattedMessages ?? string.Empty; return AircraftAnswer.Refused; }

            string names = string.Join(", ", planes.Select(p => p.Name().value).ToArray());
            AlienGroundMission.OnLaunch(planes, target != null ? target.E : Waypoint(w, Point(m)));
            Entity squadron = planes[0].HasSquadron() ? planes[0].Squadron().Value : null;
            if (squadron != null && squadron.IsOnMission())
            {
                Tell(w, "Guest launched " + names + To(target));
                return AircraftAnswer.Applied;
            }
            if (target != null && target.Item.Kind == AircraftKind.Site)
            {
                Tell(w, "Guest wants to launch " + names + To(target));
                return AircraftAnswer.AskedHost;
            }
            return AircraftAnswer.Failed;
        }

        /// <summary>
        /// The host's hangar, armory and soldiers screens, "to which base?" included, go on with what they saw when they opened.
        /// Used on an aircraft that has left since, they take its crew out in the air or give it another hangar.
        /// </summary>
        private static bool HostHasThem(World w, List<Entity> planes)
        {
            if (Session.MapClock.Shows(w, StrategyUIStates.AircraftEditor)) { return true; }
            return (Session.MapClock.Shows(w, StrategyUIStates.Armory) || Session.MapClock.Shows(w, StrategyUIStates.SoldiersManage))
                && planes.Any(p => p.DropshipIdentifier().IsNot(Xenonauts.Common.Components.DropshipIdentifier.None()));
        }

        private static AircraftAnswer Command(World w, AircraftOrderMsg m, Entry target, out string text)
        {
            text = string.Empty;
            Entry s;
            if (m.Units.Length != 1) { return AircraftAnswer.Refused; }
            if (!Current(m.Units[0], m.Revision, out s)) { return AircraftAnswer.Changed; }
            if (s.Item.Kind != AircraftKind.Squadron) { return AircraftAnswer.Refused; }
            bool home = s.E.IsOnMission<ReturnToBaseMission>();
            if (m.Action == AircraftAction.Return)
            {
                if (home) { text = "Already returning to base."; return AircraftAnswer.Refused; }
                if (!s.E.HasHomeBase()) { return AircraftAnswer.Refused; }
                XenonautSquadronSystem.MoveTo(s.E, s.E.HomeBase().Value);
                s.GuestRecall = FlightHome(s.E);
                if (s.GuestRecall == null) { return AircraftAnswer.Failed; }
                Tell(w, "Guest called " + s.Item.Name + " home");
                return AircraftAnswer.Applied;
            }
            if (home && !ReferenceEquals(FlightHome(s.E), s.GuestRecall)) { text = "This squadron was called home and cannot be sent on."; return AircraftAnswer.Refused; }
            // The game's own rule for its squadron window: low on fuel and going home means no new orders.
            FuelSystem fuel = w.GetSystem<FuelSystem>();
            if (home && s.E.SquadronMembers().Any(a => fuel.IsBingoFuel(a))) { text = "Low on fuel, returning to base."; return AircraftAnswer.Refused; }
            bool patrol = m.Action == AircraftAction.Patrol;
            if (patrol) { XenonautSquadronSystem.Patrol(s.E, Waypoint(w, s.E.Position().value)); } // as the game's own button does
            else { XenonautSquadronSystem.MoveTo(s.E, target != null ? target.E : Waypoint(w, Point(m))); }
            if (!s.E.IsOnMission() || s.E.IsOnMission<ReturnToBaseMission>()) { return AircraftAnswer.Failed; }
            Tell(w, patrol ? "Guest told " + s.Item.Name + " to patrol where it is" : "Guest sent " + s.Item.Name + To(target));
            return AircraftAnswer.Applied;
        }

        private static ReturnToBaseMission FlightHome(Entity squadron)
        {
            return squadron.IsOnMission<ReturnToBaseMission>() ? squadron.ParticipatingMission().Value.Mission().As<ReturnToBaseMission>() : null;
        }

        /// <summary>The key is known and what it stands for has not changed since the guest's list.</summary>
        private static bool Current(int key, long revision, out Entry e)
        {
            return ByKey.TryGetValue(key, out e) && e.ChangedAt <= revision && e.E.IsAlive();
        }

        private static Vector3 Point(AircraftOrderMsg m)
        {
            return new Vector3(m.X / 1000f, m.Y / 1000f, 0f);
        }

        private static bool OnMap(Vector3 p)
        {
            Vector3 size = StrategyConstants.GEOSCAPE_DIMENSIONS;
            return p.x >= 0f && p.x < size.x && p.y >= 0f && p.y <= size.y;
        }

        private static Entity Waypoint(World w, Vector3 at)
        {
            return w.GetSystem<WaypointSystem>().CreateWaypoint(at).Create(w);
        }

        private static string To(Entry target)
        {
            return target != null ? " to " + target.Item.Name : " to a point on the map";
        }

        /// <summary>The host always sees what the guest did.</summary>
        private static void Tell(World w, string text)
        {
            HostText = text;
            try
            {
                w.QueueEvent(new Common.UI.Toasts.ShowToastCommand(text, Common.Constants.DEFAULT_TOAST_LIFETIME,
                    default, default, default, default));
            }
            catch (Exception ex) { Log.Exception("aircraft toast", ex); }
        }
    }
}
