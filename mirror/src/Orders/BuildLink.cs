// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Components;
using Common.DataStructures;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using States = Xenonauts.Strategy.Components.BuildingStateMachineComponent.States;

namespace X2Coop.Orders
{
    /// <summary>
    /// Lets the guest ask for a building in a base, or for staff and soldiers. Off until the host
    /// allows it in the F6 panel (or starts with -x2coop.guestBuild=1). The guest only asks: the
    /// host checks with the game's own rules, builds through the same calls as the base screen,
    /// and the result comes back through the mirror. Demolishing and firing stay with the host.
    /// </summary>
    internal static partial class BuildLink
    {
        internal const int Scientist = 1, Engineer = 2, MaxHire = 100;
        private const float OrdersPerSecond = 2f, OrderBurst = 6f, AsksPerSecond = 4f, AskBurst = 8f;

        // ---- host ----
        private static bool? _allowed;
        private static Runtime.Runner _runner;
        private static World _world;
        private static Guid _session, _epoch;
        private static long _revision, _sequence, _sentRevision, _sentSequence, _sentFunds;
        private static ulong _print;
        private static bool _sentAllowed;
        private static float _nextScan, _nextTypes, _orderTokens, _askTokens, _tokensAt;
        private static int _dropped, _nextKey, _applied;
        private static BuildOrderMsg _lastOrder;
        private static BuildReceiptMsg _lastReceipt;
        private static readonly Dictionary<int, Entity> Bases = new Dictionary<int, Entity>();
        private static readonly Dictionary<int, Template> Types = new Dictionary<int, Template>();
        private static readonly Dictionary<int, Entity> People = new Dictionary<int, Entity>();
        private static BuildType[] _types = new BuildType[0];
        private static long _typesMaxMs;

        internal static string HostText { get; private set; }

        internal static bool HostAllowed
        {
            get { return _allowed ?? (_allowed = DebugSettings.GetInt("guestBuild", UI.Permissions.Start) != 0).Value; }
            set
            {
                _allowed = value;
                _nextScan = 0f;
                Log.Info("build: guest orders " + (value ? "allowed" : "not allowed"));
            }
        }

        // The game's placement rules do not look at the building they are given but at the one the
        // base screen is holding: nothing when that screen is closed, or the host's own when it is
        // open. While we check a guest's building, they get that one instead.
        private static Entity _checking;
        private static bool _canCheck;

        internal static void Apply(Harmony patcher)
        {
            try { ApplyClicks(patcher); }
            catch (Exception ex) { Log.Exception("build clicks", ex); }
            var target = AccessTools.DeclaredMethod(typeof(Xenonauts.Strategy.Data.Prerequisites.BuildingGridPrerequisite), "GetTargetBuilding");
            if (target == null) { Log.Warn("build: placement check not found, guest building stays off"); return; }
            patcher.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(BuildLink), nameof(TargetPrefix))));
            _canCheck = true;
        }

        private static bool TargetPrefix(ref Entity __result)
        {
            if (ReferenceEquals(_checking, null)) { return true; }
            __result = _checking;
            return false;
        }

        private static bool Ready()
        {
            return _world != null && ReferenceEquals(_world, Session.ScreenGuard.StrategyWorld)
                && !Mirror.MirrorState.HostJoinFreeze && Session.SessionHost.GuestPeerId >= 0
                && _runner != null && _runner.SessionId == _session && !_world.IsMutationDelayed();
        }

        /// <summary>Host main thread, every frame: bind to the live world, publish changes once a second.</summary>
        internal static void HostTick(Runtime.Runner runner, float now)
        {
            _runner = runner;
            int peer = Session.SessionHost.GuestPeerId;
            if (peer < 0 || now < _nextScan || Mirror.MirrorState.HostJoinFreeze || !Session.HostMapReady.Ready
                || Replication.DeltaSender.PosSent == 0 || (!HostAllowed && _epoch == Guid.Empty)) { return; }
            _nextScan = now + 1f;
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null || w.IsMutationDelayed()) { return; }
            try
            {
                if (!ReferenceEquals(w, _world) || runner.SessionId != _session) { Bind(w, runner.SessionId); }
                Publish(peer, now);
            }
            catch (Exception ex) { Drop(); _nextScan = now + 10f; Log.Exception("build tick", ex); }
        }

        private static void Bind(World w, Guid session)
        {
            Drop();
            _world = w;
            _session = session;
            _epoch = Guid.NewGuid();
            _orderTokens = OrderBurst;
            _askTokens = AskBurst;
            Log.Info("build: host gate open");
        }

        private static void Drop()
        {
            _world = null;
            _epoch = Guid.Empty;
            _revision = _sequence = _sentRevision = _sentSequence = _sentFunds = 0;
            _print = 0;
            _nextTypes = 0f;
            _lastOrder = null;
            _lastReceipt = null;
            Bases.Clear();
            Types.Clear();
            People.Clear();
            _types = new BuildType[0];
        }

        private static int KeyFor<T>(Dictionary<int, T> map, T item) where T : class
        {
            foreach (KeyValuePair<int, T> kv in map) { if (ReferenceEquals(kv.Value, item)) { return kv.Key; } }
            map[++_nextKey] = item;
            return _nextKey;
        }

        private static ulong Mix(ulong h, long v)
        {
            unchecked { for (int i = 0; i < 8; i++) { h = (h ^ (byte)(v >> (i * 8))) * 1099511628211UL; } }
            return h;
        }

        private static void Publish(int peer, float now)
        {
            if (!HostAllowed)
            {
                if (_sentAllowed && Send(peer, new BuildViewMsg { SessionId = _session, Epoch = _epoch })) { _sentAllowed = false; }
                return;
            }
            Entity player = null;
            ulong print = 14695981039346656037UL;
            var bases = new List<BuildBase>();
            foreach (Entity b in _world.GetSystem<GeoBaseSystem>().GetAliveGeoBases())
            {
                if (bases.Count >= BuildViewMsg.MaxBases || !b.HasBuildingGrid()) { continue; }
                player = player ?? b.Owner().Value;
                BuildBase line = Describe(b);
                if (line.Cells.Length > BuildViewMsg.MaxCells) { continue; }
                print = Mix(print, line.Key);
                foreach (byte c in line.Cells) { print = Mix(print, c); }
                bases.Add(line);
            }
            if (player == null) { return; } // nothing to build in yet
            if (now >= _nextTypes || Hash(bases) != _basesHash) { ScanTypes(bases); _nextTypes = now + 30f; }
            foreach (BuildType t in _types) { print = Mix(Mix(print, t.Key), t.Cost); }
            BuildHire[] hires = Hires(player);
            foreach (BuildHire h in hires) { print = Mix(Mix(print, h.Key), h.Cost); }
            if (print != _print) { _print = print; _revision++; }
            long funds = Funds(player);
            if (_sentAllowed && _revision == _sentRevision && _sequence == _sentSequence && funds == _sentFunds) { return; }
            var msg = new BuildViewMsg
            {
                SessionId = _session, Epoch = _epoch, Revision = _revision, LastSequence = _sequence, Allowed = true,
                Funds = funds, Bases = bases.ToArray(), Types = _types, Hires = hires,
            };
            if (!Send(peer, msg)) { return; }
            if (_revision != _sentRevision)
            {
                Log.Info("build: view sent revision=" + _revision + " bases=" + bases.Count + " types=" + _types.Length
                    + " hires=" + hires.Length);
            }
            _sentAllowed = true;
            _sentRevision = _revision;
            _sentSequence = _sequence;
            _sentFunds = funds;
        }

        private static ulong _basesHash;

        private static ulong Hash(List<BuildBase> bases)
        {
            ulong h = 14695981039346656037UL;
            foreach (BuildBase b in bases) { h = Mix(h, b.Key); foreach (byte c in b.Cells) { h = Mix(h, c); } }
            return h;
        }

        private static long Funds(Entity player) { return (long)Math.Floor(player.Cash().Value); }

        private static string NameOf(Entity c)
        {
            string s = c.HasName() ? c.Name().value : null;
            if (string.IsNullOrEmpty(s)) { s = "?"; }
            return s.Length > 40 ? s.Substring(0, 40) : s;
        }

        private static BuildBase Describe(Entity b)
        {
            var grid = b.BuildingGrid().value;
            var line = new BuildBase
            {
                Key = KeyFor(Bases, b), Name = NameOf(b), Width = (byte)grid.Width, Depth = (byte)grid.Depth,
                Cells = new byte[grid.Width * grid.Depth], Entity = b.ID,
            };
            for (int y = 0; y < grid.Depth; y++)
            {
                for (int x = 0; x < grid.Width; x++)
                {
                    List<Entity> cell = grid.Grid[x, y];
                    if (cell == null || cell.Count == 0) { continue; }
                    line.Cells[y * grid.Width + x] = (byte)(cell[0].IsInBuildingStateMachine(States.Constructing) ? 2 : 1);
                }
            }
            return line;
        }

        /// <summary>
        /// The base screen's own list: every building template that passes the unlock check. Like that
        /// screen, it needs a throwaway entity per template; it is gone before the frame is captured.
        /// </summary>
        private static void ScanTypes(List<BuildBase> bases)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var sys = _world.GetSystem<BuildingsManagementSystem>();
            var list = new List<BuildType>();
            foreach (var reference in StrategyConstants.BUILDINGS)
            {
                Template t = reference.Get();
                if (t == null || list.Count >= BuildViewMsg.MaxTypes) { continue; }
                Entity e = t.Create(_world);
                try
                {
                    bool open = false;
                    foreach (BuildBase b in bases) { open = open || sys.CanUnlockStateFast(Bases[b.Key], e, States.Constructing); }
                    if (!open || !e.HasSize()) { continue; }
                    Vector3 size = e.Size().value;
                    list.Add(new BuildType
                    {
                        Key = KeyFor(Types, t), Name = NameOf(e), Cost = Cost(sys, t),
                        Hours = Hours(sys, t), Width = (byte)Mathf.RoundToInt(size.x), Depth = (byte)Mathf.RoundToInt(size.y),
                        Path = PathOf(reference),
                    });
                }
                finally { e.Delete(); }
            }
            _types = list.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
            _basesHash = Hash(bases);
            if (watch.ElapsedMilliseconds > _typesMaxMs)
            {
                _typesMaxMs = watch.ElapsedMilliseconds;
                Log.Info("build: type scan took " + _typesMaxMs + " ms");
            }
        }

        private static long Cost(BuildingsManagementSystem sys, Template t)
        {
            return (long)Math.Ceiling(sys.GetCostFor(t, States.Constructing).Value);
        }

        private static int Hours(BuildingsManagementSystem sys, Template t)
        {
            try { return (int)Math.Round(sys.CalculateTimeToComplete(t, States.Constructing).TotalHours); }
            catch { return 0; }
        }

        private static BuildHire[] Hires(Entity player)
        {
            var list = new List<BuildHire>();
            Staff(list, player, Scientist, "Scientist");
            Staff(list, player, Engineer, "Engineer");
            Entity pool = Pool(player, DivisionTypeComponent.Type.Soldier);
            if (pool != null && pool.HasAssignedPersonnel())
            {
                foreach (Entity e in pool.AssignedPersonnel())
                {
                    if (list.Count >= BuildViewMsg.MaxHires) { break; }
                    list.Add(new BuildHire
                    {
                        Action = BuildAction.HireSoldier, Key = KeyFor(People, e), Name = NameOf(e),
                        Cost = (long)Math.Ceiling(e.Cash().Value), Entity = e.ID,
                    });
                }
            }
            return list.ToArray();
        }

        private static void Staff(List<BuildHire> list, Entity player, int kind, string name)
        {
            Entity pool = Pool(player, Division(kind));
            if (pool == null) { return; }
            try
            {
                long cost = (long)Math.Ceiling(_world.GetSystem<HiringPoolSystem>().GetHireCostFor(pool, 1));
                list.Add(new BuildHire { Action = BuildAction.HireStaff, Key = kind, Name = name, Cost = cost, Entity = -1 });
            }
            catch { } // an empty pool throws: nobody to hire
        }

        private static DivisionTypeComponent.Type Division(int kind)
        {
            return kind == Scientist ? DivisionTypeComponent.Type.Scientist : DivisionTypeComponent.Type.Engineer;
        }

        private static Entity Pool(Entity player, DivisionTypeComponent.Type type)
        {
            try { return _world.GetSystem<HiringPoolSystem>().GetHiringPool(player, type); }
            catch (InvalidOperationException) { return null; }
        }

        // ---- host: what the guest sends ----

        private static bool Spend(ref float tokens, float now)
        {
            float passed = Mathf.Max(0f, now - _tokensAt);
            _tokensAt = now;
            _orderTokens = Mathf.Min(OrderBurst, _orderTokens + passed * OrdersPerSecond);
            _askTokens = Mathf.Min(AskBurst, _askTokens + passed * AsksPerSecond);
            if (tokens < 1f)
            {
                if (_dropped++ % 100 == 0) { Log.Warn("build: guest sends too fast, dropped=" + _dropped); }
                return false;
            }
            tokens -= 1f;
            return true;
        }

        private static bool Mine(int peer, NetMessage msg, Guid epoch)
        {
            return HostAllowed && _epoch != Guid.Empty && epoch == _epoch
                && peer == Session.SessionHost.GuestPeerId && msg.SessionId == _session;
        }

        internal static void OnCellsReq(int peer, BuildCellsReqMsg msg)
        {
            if (!Mine(peer, msg, msg.Epoch) || !Spend(ref _askTokens, Time.realtimeSinceStartup) || !Ready()) { return; }
            Entity b;
            Template t;
            if (!Bases.TryGetValue(msg.BaseKey, out b) || !b.IsAlive() || !Types.TryGetValue(msg.TypeKey, out t) || !_canCheck) { return; }
            var sys = _world.GetSystem<BuildingsManagementSystem>();
            var grid = b.BuildingGrid().value;
            var reply = new BuildCellsMsg
            {
                SessionId = _session, Epoch = _epoch, Revision = _revision, BaseKey = msg.BaseKey, TypeKey = msg.TypeKey,
                Cells = new byte[grid.Width * grid.Depth],
            };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Entity e = Plan(b, t);
            try
            {
                _checking = e;
                bool any = false;
                bool square = Mathf.RoundToInt(e.Size().value.x) == Mathf.RoundToInt(e.Size().value.y);
                for (int turned = 0; turned < (square ? 1 : 2); turned++)
                {
                    for (int i = 0; i < reply.Cells.Length; i++)
                    {
                        Quaternion rot = Place(e, i % grid.Width, i / grid.Width, turned == 1);
                        if (!sys.CanConstructBuildingFast(b, e, e.Position().value, rot, false, false)) { continue; }
                        reply.Cells[i] |= (byte)(1 << turned);
                        any = true;
                    }
                }
                if (!any)
                {
                    // Ask again in words, once with the funds in view.
                    Result r = sys.CanConstructBuildingSlow(b, e, e.Position().value, e.Rotation().value, false, false);
                    reply.Reason = Text(r);
                }
            }
            finally { _checking = null; e.Delete(); }
            if (watch.ElapsedMilliseconds > 20) { Log.Info("build: cell check took " + watch.ElapsedMilliseconds + " ms"); }
            Send(peer, reply);
        }

        /// <summary>
        /// The game's placement check for this building, also with the base screen closed. The rules
        /// read the place from the building itself, so it is put there first.
        /// </summary>
        internal static Result MayPlace(BuildingsManagementSystem sys, Entity site, Entity building, Vector3 at, Quaternion turn, bool first = false)
        {
            building.AddPosition(at);
            building.AddRotation(turn);
            _checking = building;
            try { return sys.CanConstructBuildingSlow(site, building, at, turn, first, false); }
            finally { _checking = null; }
        }

        /// <summary>The base screen's preview entity: hidden from saves and from the mirror until it is really built.</summary>
        private static Entity Plan(Entity b, Template t)
        {
            Entity e = t.Create(_world);
            e.AddExcludeFromSerialization();
            e.AddBuildingGrid(b.BuildingGrid().value);
            return e;
        }

        private static Quaternion Place(Entity e, int x, int y, bool turned)
        {
            var o = new OrientationComponent
            {
                value = turned ? OrientationComponent.Orientation.Vertical : OrientationComponent.Orientation.Horizontal,
            };
            Quaternion rot = o.ToRotation();
            e.AddPosition(new Vector3(x, y));
            e.AddOrientation(o.value);
            e.AddRotation(rot);
            return rot;
        }

        private static string Text(Result r)
        {
            string s = r.FormattedMessages ?? string.Empty;
            s = s.Replace("\r", string.Empty).Trim();
            return s.Length > 160 ? s.Substring(0, 160) : s;
        }

        internal static void OnOrder(int peer, BuildOrderMsg msg)
        {
            // Old epochs, wrong peers and floods get no answer.
            if (!Mine(peer, msg, msg.Epoch) || !Spend(ref _orderTokens, Time.realtimeSinceStartup)) { return; }
            if (_lastOrder != null && msg.SameAs(_lastOrder)) { Send(peer, _lastReceipt); return; } // a resend: same answer, no second build
            string text = string.Empty;
            BuildCode code;
            if (msg.Sequence != _sequence + 1) { Answer(peer, msg, BuildCode.BadSequence, null); return; }
            // Not in Ready(): lists still go out while the host reads a box. A building warning does not look at the cells again.
            if (!Ready() || Session.HostHands.Deciding(_world)) { Answer(peer, msg, BuildCode.NotReady, null); return; }
            try
            {
                Publish(peer, Time.realtimeSinceStartup); // compare against the base as it is now
                code = msg.Revision != _revision ? BuildCode.Stale
                    : msg.Action == BuildAction.Construct ? Construct(msg, out text) : Hire(msg, out text);
            }
            catch (Exception ex) { code = BuildCode.Unknown; Log.Exception("build order", ex); }
            _sequence = msg.Sequence;
            _lastOrder = msg;
            if (code == BuildCode.Applied) { _applied++; }
            Answer(peer, msg, code, text);
            _nextScan = 0f; // publish the result at once
            if (code == BuildCode.Unknown) { Drop(); } // a new epoch reads everything afresh
        }

        private static void Answer(int peer, BuildOrderMsg msg, BuildCode code, string text)
        {
            var r = new BuildReceiptMsg { SessionId = _session, Epoch = msg.Epoch, Sequence = msg.Sequence, Code = code, Text = text };
            if (ReferenceEquals(msg, _lastOrder)) { _lastReceipt = r; }
            Log.Info("build: order seq=" + msg.Sequence + " " + msg.Action + " -> " + code
                + (string.IsNullOrEmpty(text) ? string.Empty : " (" + text.Replace("\n", " / ") + ")"));
            Send(peer, r);
        }

        private static BuildCode Construct(BuildOrderMsg msg, out string text)
        {
            Entity b;
            Template t;
            text = string.Empty;
            if (!Bases.TryGetValue(msg.BaseKey, out b) || !b.IsAlive() || !Types.TryGetValue(msg.Target, out t)) { return BuildCode.Stale; }
            if (!_canCheck) { return BuildCode.Refused; }
            var sys = _world.GetSystem<BuildingsManagementSystem>();
            Entity e = Plan(b, t);
            bool built = false;
            try
            {
                _checking = e;
                Quaternion rot = Place(e, msg.X, msg.Y, msg.Turned);
                Vector3 pos = e.Position().value;
                Result can = sys.CanConstructBuildingSlow(b, e, pos, rot, false, false);
                if (can.Failed) { text = Text(can); return BuildCode.Refused; }
                Result warn = sys.CheckConstructing(b, e, pos, rot);
                if (warn.Failed && !msg.Confirmed) { text = Text(warn); return BuildCode.NeedsConfirm; }
                _checking = null;
                Entity player = b.Owner().Value;
                long before = Funds(player);
                e.RemoveExcludeFromSerialization();
                built = true; // from here the building may exist, so never delete it on an error
                sys.ConstructBuilding(b, e, pos, rot, false);
                if (!e.IsInBuildingStateMachine(States.Constructing) || !ReferenceEquals(e.BuildSite().Value, b)) { return BuildCode.Unknown; }
                text = NameOf(e);
                HostText = "The guest started a building: " + text + " in " + NameOf(b) + ".";
                Log.Info("build: constructing e=" + e.ID + " cell=" + msg.X + "," + msg.Y + (msg.Turned ? " turned" : string.Empty)
                    + " funds " + before + " -> " + Funds(player));
                return BuildCode.Applied;
            }
            finally { _checking = null; if (!built) { e.Delete(); } }
        }

        private static BuildCode Hire(BuildOrderMsg msg, out string text)
        {
            Entity b;
            text = string.Empty;
            if (!Bases.TryGetValue(msg.BaseKey, out b) || !b.IsAlive()) { return BuildCode.Stale; }
            Entity player = b.Owner().Value;
            var sys = _world.GetSystem<PersonnelManagementSystem>();
            Entity pool;
            HirePersonnelCommand order;
            Result can;
            int want = msg.Quantity;
            if (msg.Action == BuildAction.HireStaff)
            {
                if ((msg.Target != Scientist && msg.Target != Engineer) || msg.Quantity < 1 || msg.Quantity > MaxHire) { return BuildCode.Refused; }
                pool = Pool(player, Division(msg.Target));
                if (pool == null) { return BuildCode.Refused; }
                can = sys.CanHire(pool, msg.Quantity, b, false);
                order = can.Failed ? null : HirePersonnelCommand.FromPoolGeneric(b, pool, msg.Quantity, true, false, true);
                text = msg.Quantity + " " + (msg.Target == Scientist ? "scientist(s)" : "engineer(s)");
            }
            else if (msg.Action == BuildAction.HireSoldier)
            {
                var who = new List<Entity>();
                pool = Pool(player, DivisionTypeComponent.Type.Soldier);
                foreach (int key in new[] { msg.Target }.Concat(msg.Also))
                {
                    Entity one;
                    if (pool == null || !People.TryGetValue(key, out one) || !one.IsAlive() || who.Contains(one)
                        || !pool.HasAssignedPersonnel() || !pool.AssignedPersonnel().Values.Contains(one)) { return BuildCode.Stale; }
                    who.Add(one);
                }
                want = who.Count;
                can = sys.CanHire(who.Cast<IComposable>(), b, false);
                order = can.Failed ? null : HirePersonnelCommand.FromPoolSpecific(b, pool, who.ToArray(), false, false, true);
                text = want == 1 ? NameOf(who[0]) : want + " soldiers";
            }
            else { return BuildCode.Refused; }
            if (can.Failed) { text = Text(can); return BuildCode.Refused; }
            int staff = Staff(b);
            long before = Funds(player);
            _world.HandleEvent(order);
            int hired = Staff(b) - staff;
            Log.Info("build: hired " + hired + " funds " + before + " -> " + Funds(player));
            if (hired != want) { return BuildCode.Unknown; }
            HostText = "The guest hired " + text + " for " + NameOf(b) + ".";
            return BuildCode.Applied;
        }

        private static int Staff(Entity b) { return b.HasAssignedPersonnel() ? b.AssignedPersonnel().Values.Count : 0; }

        private static bool Send(int peer, NetMessage msg)
        {
            byte[] wire = msg != null ? MsgCodec.Encode(msg) : null;
            return wire != null && _runner != null && _runner.Transport != null
                && _runner.Transport.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        // ---- guest ----
        internal static BuildViewMsg GuestView { get; private set; }
        internal static BuildCellsMsg GuestCells { get; private set; }
        internal static BuildOrderMsg GuestConfirm { get; private set; } // the host asks "are you sure?"
        internal static string GuestText { get; private set; }
        private static BuildOrderMsg _pending;
        private static long _usedSequence;
        private static float _retryAt;
        private static int _tries;

        /// <summary>True until the answer and a view that includes it have both arrived.</summary>
        internal static bool Waiting
        {
            get { return _pending != null || (GuestView != null && GuestView.LastSequence < _usedSequence); }
        }

        internal static void OnView(BuildViewMsg v)
        {
            if (GuestView == null || GuestView.Epoch != v.Epoch)
            {
                if (_pending != null) { GuestText = "The host could not confirm that. Look at the base first."; }
                _pending = null;
                _usedSequence = 0;
                GuestCells = null;
                GuestConfirm = null;
            }
            else if (v.Allowed && (v.Revision < GuestView.Revision || v.LastSequence < GuestView.LastSequence)) { return; }
            if (GuestCells != null && GuestCells.Revision != v.Revision) { GuestCells = null; }
            GuestView = v.Allowed ? v : null;
            if (!v.Allowed) { _pending = null; }
        }

        internal static void OnCells(BuildCellsMsg m)
        {
            if (GuestView == null || m.Epoch != GuestView.Epoch) { return; }
            GuestCells = m;
            _cellsAt = Time.realtimeSinceStartup;
        }

        private static float _cellsAt;

        internal static void OnReceipt(BuildReceiptMsg r)
        {
            BuildOrderMsg p = _pending;
            if (p == null || r.Epoch != p.Epoch || r.Sequence != p.Sequence) { return; }
            _pending = null;
            _clickCode = r.Code;
            GuestConfirm = r.Code == BuildCode.NeedsConfirm ? p : null;
            bool consumed = r.Code != BuildCode.BadSequence && r.Code != BuildCode.NotReady;
            if (consumed) { _usedSequence = r.Sequence; }
            string what = string.IsNullOrEmpty(r.Text) ? string.Empty : r.Text;
            GuestText = r.Code == BuildCode.Applied ? "Done: " + what + "."
                : r.Code == BuildCode.NeedsConfirm ? what
                : r.Code == BuildCode.Stale || r.Code == BuildCode.BadSequence ? "The base has changed. Try again."
                : r.Code == BuildCode.NotReady ? "The host is busy. Try again."
                : r.Code == BuildCode.Unknown ? "The host could not confirm that. Look at the base first."
                : "Not possible: " + (what.Length == 0 ? "the host's game refused." : what);
            Log.Info("build: receipt seq=" + r.Sequence + " " + r.Code + " (" + what.Replace("\n", " / ") + ")");
        }

        private static bool GuestReady(Runtime.Runner runner)
        {
            return runner != null && runner.Transport != null && GuestView != null && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active;
        }

        internal static void AskCells(Runtime.Runner runner, int baseKey, int typeKey)
        {
            if (!GuestReady(runner)) { return; }
            _runner = runner;
            Send(runner.Transport.ServerPeerId, new BuildCellsReqMsg
            {
                SessionId = runner.SessionId, Epoch = GuestView.Epoch, BaseKey = baseKey, TypeKey = typeKey,
            });
        }

        /// <summary>Guest asks the host for one thing. The fields that identify the order are filled in here.</summary>
        internal static bool Order(Runtime.Runner runner, BuildOrderMsg o)
        {
            if (Session.SessionClient.HostBusy) { GuestText = Session.SessionClient.HostBusyText; return false; }
            if (!GuestReady(runner) || Waiting) { return false; }
            o.SessionId = runner.SessionId;
            o.Epoch = GuestView.Epoch;
            o.Revision = GuestView.Revision;
            o.Sequence = GuestView.LastSequence + 1;
            _runner = runner;
            GuestConfirm = null;
            if (!Send(runner.Transport.ServerPeerId, o)) { return false; }
            _pending = o;
            _tries = 1;
            _retryAt = Time.realtimeSinceStartup + 5f;
            GuestText = "Asking the host...";
            Log.Info("build: asked seq=" + o.Sequence + " " + o.Action);
            return true;
        }

        /// <summary>Guest, every frame: the exact same request again if no answer came. The host answers it once.</summary>
        internal static void GuestTick(Runtime.Runner runner, float now)
        {
            if (GuestView != null && GuestView.SessionId != runner.SessionId) { Reset(); return; } // a new session: old keys mean nothing
            ClickTick(now);
            if (_pending == null || now < _retryAt) { return; }
            if (_tries >= 3 || !GuestReady(runner) || runner.SessionId != _pending.SessionId)
            {
                _pending = null;
                GuestText = "No answer from the host.";
                Log.Warn("build: no answer");
                return;
            }
            _tries++;
            _retryAt = now + 5f;
            Send(runner.Transport.ServerPeerId, _pending);
        }

        /// <summary>Session over, on either side. The host's own choice to allow orders stays.</summary>
        internal static void Reset()
        {
            Drop();
            _session = Guid.Empty;
            _sentAllowed = false;
            _nextScan = 0f;
            HostText = null;
            GuestView = null;
            GuestCells = null;
            GuestConfirm = null;
            GuestText = null;
            _pending = null;
            _usedSequence = 0;
            ForgetClick();
        }
    }
}
