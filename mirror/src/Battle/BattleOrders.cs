using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using Common.Boards.System;
using Common;
using Common.Components;
using Common.DataStructures;
using Common.FSM.Systems;
using Common.Mechanics.Factions;
using Common.RPG;
using Common.UI.Toasts;
using Common.Util;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.Common.Assets.Identifiers;
using Xenonauts.Common.Components;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Boards.Natures;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Components.Groups;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Scripts;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Host side of guest soldier orders. Off unless the HOST turns it on (see BattleSwitches).
    /// The guest never decides anything: it names a soldier, an action and a target; the host checks
    /// the order as it would a stranger's, then sends it down the path the game's own buttons use
    /// (an act command through ActionSystem), and reports what came of it. Who commands whom is kept
    /// here only.
    /// </summary>
    internal static class BattleOrders
    {
        private const float PublishEvery = 0.5f, JobLimit = 90f, CarryFor = 0.3f;

        private static Runtime.Runner _runner;
        private static World _world;       // the battle guest orders are open for
        private static World _squadWorld;  // the battle GuestUnits belongs to; outlives a reconnect
        private static Guid _session, _epoch;
        private static OrderGate _gate;
        private static readonly TurnVote Vote = new TurnVote();
        private static readonly Dictionary<Entity, int> Keys = new Dictionary<Entity, int>();
        private static readonly Dictionary<int, Entity> ByKey = new Dictionary<int, Entity>();
        private static readonly HashSet<Entity> GuestUnits = new HashSet<Entity>();
        private static bool _split;        // GuestUnits was filled for _squadWorld; it may be empty by the host's choice
        private static int _nextKey;
        private static float _nextScan, _nextWaitToast;
        private static byte[] _sentView;
        private static bool _passing;
        private static Job _job;

        /// <summary>The order being carried out.</summary>
        private sealed class Job
        {
            internal long Sequence;
            internal int Peer;
            internal BattleOrder Order;
            internal Entity Soldier, Item;
            internal Act Act;
            internal float Since;
            internal string Before;
            internal bool Stopping;
        }

        internal static bool HostEnabled { get { return BattleSwitches.Command; } }

        internal static bool Bound { get { return _world != null; } }

        // ---- the battle ----

        /// <summary>The battle on screen, or null. XenonautsMain.CurrentWorld stays empty; the screen holds the world.</summary>
        internal static World BattleWorld()
        {
            XenonautsMain main = XenonautsMain.Instance;
            var screen = main == null || main.ScreenManager == null ? null : main.ScreenManager.GetCurrentScreen() as GroundCombatScreen;
            World w = screen == null ? null : screen.World;
            return w != null && w.Initialized && w.GetSystem<GroundCombatLogicSystem>() != null ? w : null;
        }

        internal static Entity Player(World w) { return w.GetPlayer(XenonautsConstants.Players.XENONAUT); }

        internal static int Round(World w)
        {
            Entity mission = w.FindTagged<MissionTag>();
            return mission == null || !mission.HasRounds() ? 0 : mission.Rounds().Value.Round();
        }

        /// <summary>True while the game would take orders from the player at this PC.</summary>
        internal static bool PlayersTurn(World w)
        {
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            Entity me = Player(w);
            return me != null && logic.IsInPhase(GCPhases.TURN_CONTROL) && ReferenceEquals(logic.GetStep(), Steps.MAIN)
                && Equals(w.FindTagged<TurnOwnerPlayerTag>(), me) && w.FindTagged<GameLockTag>() == null
                && TurnOpen(w.GetSystem<GroundCombatUIStateSystem>());
        }

        private static readonly System.Reflection.FieldInfo TurnPromise = AccessTools.Field(typeof(GroundCombatUIStateSystem), "_turnPromise");
        private static readonly System.Reflection.FieldInfo EndReport = AccessTools.Field(typeof(GroundCombatLogicSystem), "_endGameReport");

        private static bool TurnOpen(GroundCombatUIStateSystem ui) { return ui != null && TurnPromise != null && TurnPromise.GetValue(ui) != null; }

        private static List<Entity> Squad(World w)
        {
            Entity me = Player(w);
            IEnumerable<Entity> all = me == null ? null : me.Controlling();
            return all == null ? new List<Entity>()
                : all.Where(e => e.IsMemberOfCombatants()).OrderBy(e => e.ID).ToList();
        }

        private static bool Able(Entity soldier)
        {
            return soldier.IsCombatantConsciousOnBoard() && Equals(soldier.Controller().Value, Player(_world));
        }

        private static bool Acting(Entity soldier)
        {
            return !soldier.IsAnimationIdle() || Acts().Any(a => Equals(a.Actor, soldier));
        }

        private static IEnumerable<Act> Acts() { return _world.GetSystem<ActionSystem>().AllActs.Select(t => t.Z); }

        // ---- per frame ----

        /// <summary>Host main thread, every frame.</summary>
        internal static void HostTick(Runtime.Runner runner, float now)
        {
            if (!HostEnabled && _world == null) { return; }
            _runner = runner;
            int peer = Peer();
            World w = IsHost(runner) ? BattleWorld() : null;
            if (!ReferenceEquals(w, _squadWorld)) { _squadWorld = w; GuestUnits.Clear(); _split = false; }
            bool open = w != null && peer >= 0 && HostEnabled;
            if (_world != null && (!open || !ReferenceEquals(w, _world) || Session(runner) != _session))
            {
                // The guest left, or lost its command, while the host was waiting for it. Ending the turn is up to
                // the host now: the guest's soldiers are theirs again and may still have something to do.
                if (Vote.Host && !open && ReferenceEquals(w, _world))
                {
                    w.QueueEvent(new ShowToastCommand(peer >= 0 // still here, so the host took the command away
                        ? "Your friend no longer commands soldiers. They are all yours. End the turn when you are done."
                        : "Your friend is out of the battle. Their soldiers are yours. End the turn when you are done.", Constants.DEFAULT_TOAST_LIFETIME));
                }
                if (peer >= 0) { SendClosed(peer, Session(runner)); }
                Drop();
            }
            if (!open) { return; }
            if (_world == null)
            {
                if (now < _nextScan) { return; }
                _nextScan = now + PublishEvery;
                if (!PlayersTurn(w) || Squad(w).Count == 0) { return; }
                Bind(w, Session(runner));
            }
            Vote.Begin(Round(_world));
            StepJob(now);
            // Not behind an open box: "Save and quit" would then quit without a save, as the enemy's turn has begun.
            if (Vote.Host && _job == null && Vote.MayEnd(GuestCanAct()) && PlayersTurn(_world) && !X2Coop.Session.HostHands.Deciding(_world)) { EndTurn(_world); }
            if (now >= _nextScan)
            {
                _nextScan = now + PublishEvery;
                try { KeepOwnSelected(); }
                catch (Exception ex) { Log.Exception("battle selection", ex); }
                Publish(peer);
            }
        }

        /// <summary>Tells the guest that it commands nobody any more.</summary>
        private static void SendClosed(int peer, Guid session)
        {
            var msg = new BattleSquadMsg { SessionId = session };
            byte[] wire = MsgCodec.Encode(msg);
            if (wire != null) { Send(peer, msg.Type, wire); }
        }

        private static bool IsHost(Runtime.Runner r)
        {
            return r != null && r.Transport != null && r.Transport.CurrentRole == NetTransport.Role.Host;
        }

        private static void Bind(World w, Guid session)
        {
            _world = w;
            _session = session;
            _epoch = Guid.NewGuid();
            _gate = new OrderGate(_epoch);
            List<Entity> squad = Squad(w);
            if (!_split)
            {
                _split = true;
                // Late in a battle the squad still lists its dead: "you always keep one" must mean one who can fight.
                List<Entity> able = squad.Where(Able).ToList();
                for (int i = 0; i < able.Count; i++)
                {
                    if (BattleRules.GuestOwnsByDefault(i, able.Count, BattleSwitches.Share)) { GuestUnits.Add(able[i]); }
                }
            }
            Log.Info("battle: orders open round=" + Round(w) + " squad=" + squad.Count + " guest=" + GuestUnits.Count(squad.Contains));
        }

        private static void Drop()
        {
            _world = null;
            View = null;
            _gate = null;
            _job = null;
            _sentView = null;
            Missing.Clear();
            Keys.Clear();
            ByKey.Clear();
            Vote.Begin(-1);
        }

        private static int Key(Entity e)
        {
            int k;
            if (!Keys.TryGetValue(e, out k))
            {
                Keys[e] = k = ++_nextKey;
                ByKey[k] = e;
            }
            return k;
        }

        private static Entity Find(int key)
        {
            Entity e;
            return ByKey.TryGetValue(key, out e) && e.IsAlive() ? e : null;
        }

        /// <summary>A guest has been given soldiers in this battle: things move that the host did not click.</summary>
        internal static bool Shared(World w) { return w != null && _split && ReferenceEquals(w, _squadWorld); }

        /// <summary>An order of the guest is being carried out.</summary>
        internal static bool Running { get { return _job != null; } }

        // ---- who commands whom ----

        /// <summary>The host gives a soldier to the guest, or takes it back.</summary>
        internal static void SetOwner(int key, bool guest)
        {
            Entity e = _world == null ? null : Find(key);
            if (e == null || !Squad(_world).Contains(e)) { return; }
            if (guest) { GuestUnits.Add(e); } else { GuestUnits.Remove(e); }
            Log.Info("battle: soldier " + key + " -> " + (guest ? "guest" : "host"));
            _nextScan = 0f;
        }

        /// <summary>
        /// The host's "next soldier" and End Turn button step over these: the guest moves them. A guest who cannot
        /// see the battle moves nobody, and End turn must stop at soldiers who have done nothing.
        /// </summary>
        internal static bool GuestCommands(Entity soldier)
        {
            return HostEnabled && _world != null && ReferenceEquals(soldier.World, _world) && GuestUnits.Contains(soldier) && !BattleWatch.Blind;
        }

        // ---- the host's own clicks on the guest's soldiers ----

        private static bool _ordering;     // the guest's order is being handed to the game right now
        private static bool _again;        // a refused portrait stays lit unless the right one is lit again
        private static float _nextNotYours;

        /// <summary>
        /// The host clicked this for a soldier the guest commands: say so and do nothing. A guest who cannot see
        /// the battle moves nobody, so then the host may. Taking a soldier back in the F6 panel opens it again.
        /// </summary>
        internal static bool HostMayNot(Entity soldier, bool clicked, bool alsoWhileWalking = false)
        {
            try
            {
                if (!clicked || _ordering || soldier == null || !GuestCommands(soldier)) { return false; }
                bool runs = !alsoWhileWalking && _job != null && Equals(_job.Soldier, soldier);
                if (!BattleRules.HostMayNot(clicked, true, _ordering, runs, PlayersTurn(_world))) { return false; }
                float now = Time.realtimeSinceStartup;
                if (now >= _nextNotYours)
                {
                    _nextNotYours = now + 1.5f;
                    Log.Info("battle: the host clicked the guest's soldier " + Key(soldier) + ", refused");
                    _world.QueueEvent(new ShowToastCommand(BattleWords.NotYours(Label(soldier)), Constants.DEFAULT_TOAST_LIFETIME));
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception("battle not-yours", ex);
                return false; // never lock the host out of the battle
            }
        }

        /// <summary>The host tried to select the guest's soldier. The one selected before stays, and is lit again.</summary>
        internal static bool HostMayNotSelect(Entity soldier)
        {
            if (!HostMayNot(soldier, true, true)) { return false; }
            _again = true;
            _nextScan = 0f;
            return true;
        }

        /// <summary>The host's selected soldier, when that is one the guest commands.</summary>
        internal static Entity SelectedOfGuest()
        {
            Entity me = _world == null ? null : Player(_world);
            Entity now = me != null && me.HasSelectedCombatant() ? me.SelectedCombatant().Value : null;
            return now != null && GuestCommands(now) ? now : null;
        }

        /// <summary>The game may start a turn with any soldier selected. The host starts with one of its own.</summary>
        private static void KeepOwnSelected()
        {
            bool again = _again;
            _again = false;
            if (BattleWatch.Blind || !PlayersTurn(_world)) { return; }
            Entity me = Player(_world);
            if (SelectedOfGuest() != null)
            {
                Entity own = Squad(_world).FirstOrDefault(e => !GuestUnits.Contains(e) && Able(e));
                if (own != null) { me.LinkToSelectedCombatant(own); }
            }
            else if (again && me.HasSelectedCombatant()) { me.LinkToSelectedCombatant(me.SelectedCombatant().Value); }
        }

        /// <summary>The soldiers the guest commands and who still stand, for the marks on the screen.</summary>
        internal static List<Entity> OfGuest()
        {
            return _world == null || !HostEnabled || BattleWatch.Blind ? new List<Entity>() : Squad(_world).Where(e => GuestUnits.Contains(e)).ToList();
        }

        /// <summary>The host's End turn waits for the guest, as in <see cref="BeforeEndTurn"/>. Before a battle is shared out it is a guess: the guest gets some.</summary>
        internal static bool EndTurnWaits { get { return HostEnabled && (_world == null ? !_split || GuestUnits.Count > 0 : !Vote.Guest && GuestCanAct()); } }

        private static bool GuestCanAct() { return !BattleWatch.Blind && Squad(_world).Any(e => GuestUnits.Contains(e) && Able(e)); }

        // ---- the view ----

        internal static BattleSquadMsg View { get; private set; }

        private static void Publish(int peer)
        {
            BattleSquadMsg msg = Describe();
            byte[] wire = MsgCodec.Encode(msg);
            if (wire == null || (_sentView != null && wire.SequenceEqual(_sentView))) { return; }
            if (!Send(peer, msg.Type, wire)) { return; }
            _sentView = wire;
            View = msg;
        }

        private static BattleSquadMsg Describe()
        {
            Entity me = Player(_world);
            var soldiers = new List<BattleSoldier>();
            // One unit the game has half taken away must not cost the guest the whole list.
            foreach (Entity e in Squad(_world).Where(e => e.HasAddress()).Take(BattleSquadMsg.MaxSoldiers))
            {
                try { soldiers.Add(Describe(e)); }
                catch (Exception ex) { LeftOut(e, ex); }
            }
            var targets = new List<BattleTarget>();
            foreach (Entity e in Visible(me).Take(BattleSquadMsg.MaxTargets))
            {
                Address at = e.Address().value;
                targets.Add(new BattleTarget { Key = Key(e), Id = e.ID, Name = Label(e) + (Out(e) ? " (knocked out)" : string.Empty), Floor = at.floor, I = at.i, J = at.j });
            }
            return new BattleSquadMsg
            {
                SessionId = _session, Epoch = _epoch, Round = Round(_world), PlayersTurn = PlayersTurn(_world),
                HostReady = Vote.Host, GuestReady = Vote.Guest, LastSequence = _gate.LastSequence,
                Soldiers = soldiers.ToArray(), Targets = targets.OrderBy(t => t.Key).ToArray(),
            };
        }

        private static BattleSoldier Describe(Entity e)
        {
            Address at = e.Address().value;
            return new BattleSoldier
            {
                Key = Key(e), Id = e.ID, Name = Label(e), Yours = GuestUnits.Contains(e), Able = Able(e), Crouched = CrouchAct.IsCrouching(e),
                Floor = at.floor, I = at.i, J = at.j, Facing = Facing(e),
                Time = (int)e.TimeUnits().Value, TimeMax = (int)e.TimeUnits().Maximum,
                Health = (int)e.HitPoints().Value, HealthMax = (int)e.HitPoints().Maximum,
                Items = Items(e).Take(BattleSquadMsg.MaxItems).Select(i => DescribeItem(e, i)).ToArray(),
            };
        }

        private static readonly HashSet<int> Missing = new HashSet<int>(); // said once each

        private static void LeftOut(Entity e, Exception ex)
        {
            if (Missing.Add(e.ID)) { Log.Exception("battle: soldier " + e.ID + " left out of the guest's list", ex); }
        }

        /// <summary>
        /// Living units the player side can see and does not command, knocked out ones too: the game lets a forced shot
        /// finish them. Nothing else ever gets a target key.
        /// </summary>
        private static IEnumerable<Entity> Visible(Entity player)
        {
            return _world.FindGroup<CombatantsGroup>().Where(e => !Equals(e.Controller()?.Value, player)
                && e.IsMemberOfOnBoard() && e.HasAddress() && (e.IsCombatantConscious() || Out(e)) && SightSystem.IsCombatantVisibleFor(player, e));
        }

        /// <summary>Knocked out, but alive.</summary>
        private static bool Out(Entity e) { return e.HasLifeStatus() && e.LifeStatus().IsUnconscious(); }

        /// <summary>A civilian or VIP who can be told to run: the only units a "use" may name as a thing. Never for a shot.</summary>
        private static bool CanBeSentOff(Entity x)
        {
            return x != null && x.IsMemberOfCombatants() && x.HasFootprint() && x.Footprint().value.Count > 0 && x.HasRank() && Equals(x.Rank(), Xenonauts.Common.Components.Combatant.Rank.Civilian()) && x.IsCombatantConsciousOnBoard()
                && x.HasAddress() && SightSystem.IsCombatantVisibleFor(Player(_world), x);
        }

        /// <summary>
        /// What a soldier can use without opening its pack: both hands, then thrown items on the belt. The game does not
        /// count a medikit as a weapon, so WeaponsInHands leaves it out, though its battle screen shows it in the second slot.
        /// </summary>
        internal static List<Entity> Items(Entity soldier)
        {
            var found = new List<Entity>();
            if (soldier.HasActiveItem()) { found.Add(soldier.ActiveItem().Value); }
            foreach (Entity e in soldier.WeaponsInHands()) { if (!found.Contains(e)) { found.Add(e); } }
            if (soldier.InventorySlots() != null && BeltSlot != null)
            {
                foreach (IInventorySlotType hand in HandSlots)
                {
                    foreach (Entity e in soldier.InventorySlots().GetInventoryOfSlot(hand)) { if (!found.Contains(e)) { found.Add(e); } }
                }
                foreach (Entity e in soldier.InventorySlots().GetInventoryOfSlot(BeltSlot))
                {
                    if (e.HasWeaponType() && e.WeaponType().IsGrenade() && !found.Contains(e)) { found.Add(e); }
                }
            }
            Entity flare = Flare(soldier);
            if (flare != null && !found.Contains(flare)) { found.Add(flare); }
            return found.Where(e => e.HasAbilities()).ToList();
        }

        /// <summary>
        /// On a night mission the game makes one flare that all its human soldiers throw from; nobody carries it.
        /// Same rule as the battle screen (GCPlayerControlElement.GetFlare). By day there is no such item.
        /// </summary>
        private static Entity Flare(Entity soldier)
        {
            if (!soldier.HasBodyIdentifier()) { return null; }
            BodyIdentifierComponent body = soldier.BodyIdentifier();
            if (Equals(body.species, Species.Mechanical()) || !Equals(body.group, RoleGroup.Xenonaut())) { return null; }
            Entity flare = soldier.World.FindTagged(GroundCombatConstants.NIGHT_MISSION_FLARE_TAG);
            return flare != null && flare.IsAlive() ? flare : null;
        }

        // By name: naming the type here would need a reference to another of the game's assemblies.
        private static IInventorySlotType Slot(string name)
        {
            return AccessTools.Method("Xenonauts.Common.Components.Item.CombatantSlots:" + name)?.Invoke(null, null) as IInventorySlotType;
        }

        private static readonly IInventorySlotType BeltSlot = Slot("Belt");
        private static readonly IInventorySlotType[] HandSlots = new[] { Slot("Primary"), Slot("Secondary") }.Where(s => s != null).ToArray();

        internal static IEnumerable<string> Modes(Entity item)
        {
            return item.Abilities().Keys.Where(k => Usable(item.Abilities().FindAbility(k)));
        }

        private static bool Usable(Ability a) { return a != null && a.IsUserInteractive() && a.HasConflictCreator(); }

        private static BattleItem DescribeItem(Entity soldier, Entity item)
        {
            string[] modes = Modes(item).Take(BattleSquadMsg.MaxModes).ToArray();
            float max = soldier.UnmodifiedTimeUnits().Maximum;
            Entity ammo = item.HasLoadedAmmo() ? item.LoadedAmmo().Value : null;
            bool counts = ammo != null && ammo.HasShots();
            return new BattleItem
            {
                Key = Key(item), Id = item.ID, Name = Label(item), Modes = modes,
                Costs = modes.Select(m => Cost(soldier, item, m, max)).ToArray(),
                Ammo = counts ? (int)ammo.Shots().Value : -1, AmmoMax = counts ? (int)ammo.Shots().Maximum : -1,
            };
        }

        private static int Cost(Entity soldier, Entity item, string mode, float max) { return Mathf.RoundToInt(ExactCost(soldier, item, mode, max)); }

        private static float ExactCost(Entity soldier, Entity item, string mode, float max)
        {
            Ability a = item.Abilities().FindAbility(mode);
            return a.GetTotalTimeUnitsCost(max, new AbilityCostContext(soldier, item, a.GetConflictType(), mode));
        }

        internal static string Label(Entity e)
        {
            string s = e.HasName() ? e.Name().value : null;
            if (string.IsNullOrEmpty(s)) { return "Unit"; }
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        internal static int Facing(Entity e)
        {
            if (!e.HasDirection()) { return 255; } // a body the game has taken off the board
            Address at = e.Address().value;
            for (int i = 0; i < Around.Length; i++) { if (!TurnAct.NeedsToTurnToFace(e, at + Around[i] * 2)) { return i; } }
            return 255;
        }

        /// <summary>The eight neighbours, in Facing order: +I first, then towards +J.</summary>
        internal static readonly Address[] Around =
        {
            new Address(0, 1, 0), new Address(0, 1, 1), new Address(0, 0, 1), new Address(0, -1, 1),
            new Address(0, -1, 0), new Address(0, -1, -1), new Address(0, 0, -1), new Address(0, 1, -1),
        };

        // ---- orders ----

        internal static void OnOrder(int peer, BattleOrderMsg msg)
        {
            if (!HostEnabled || _world == null || peer != Peer() || msg.SessionId != _session) { return; }
            BattleOrder o = msg.Order;
            if (o.Action == BattleAction.Stop) { StopWalk(o); return; }
            float now = Time.realtimeSinceStartup;
            // Every order gets an answer, also one that came too fast: the guest gives no other until it has it.
            BattleCode code = _gate.Admit(o.Epoch, o.Sequence, now);
            Entity soldier = null;
            string detail = string.Empty;
            if (code == BattleCode.None)
            {
                _ordering = true;
                try { code = Take(peer, o, now, out soldier, ref detail); }
                catch (Exception ex)
                {
                    Log.Exception("battle order", ex);
                    _job = null;
                    code = BattleCode.Unknown;
                }
                finally { _ordering = false; }
            }
            if (Vote.Ordered(code)) { _nextScan = 0f; }
            if (code == BattleCode.None) { return; }
            Reply(peer, o, code, soldier, null, detail);
        }

        /// <summary>Checks one order against the battle and starts it. None = it is now running.</summary>
        /// <summary>
        /// As the host's own click during a walk. It is no order of its own: no number, no answer. The walk ends
        /// at the next tile and answers "stopped". Anything that does not fit the running walk is ignored.
        /// </summary>
        private static void StopWalk(BattleOrder o)
        {
            Job j = _job;
            if (j == null || j.Stopping || !BattleRules.Stops(o, j.Order)) { return; }
            j.Stopping = true;
            Log.Info("battle: the guest stops order seq=" + o.Sequence);
            _ordering = true;
            try { _world.GetSystem<ActionSystem>().AbortAllActsOfActor(new AttemptAbortAllActsOfActorCommand(j.Soldier, true)); }
            catch (Exception ex) { Log.Exception("battle stop", ex); }
            finally { _ordering = false; }
        }

        // The flag AbortMissionGCObjective.SetExtractNatureOnCombatant sets and the portrait's button reads.
        private const GCCombatantMetaComponent.Type CanExtract = (GCCombatantMetaComponent.Type)131072;

        /// <summary>
        /// The move itself is over at once. The job stays open a moment longer, because the game then puts the right
        /// item in the soldier's hands with an act of its own, and so that the guest has the change before the answer.
        /// </summary>
        private static BattleCode Carry(Job job, ref string detail)
        {
            int id = job.Order.Thing;
            Entity item = _world.EntityManager.IsAlive(id) ? _world.EntityManager.GetEntity(id) : null;
            BattleCode code = BattlePack.Move(_world, job.Soldier, item, job.Order.Mode, ref detail);
            return code == BattleCode.Done ? BattleCode.None : code;
        }

        /// <summary>As the "extract" button on a soldier's portrait, which the game shows where a soldier may leave.</summary>
        private static BattleCode Extract(Job job)
        {
            if (!job.Soldier.GCCombatantMeta().Has(CanExtract)) { return BattleCode.NotAble; }
            return Run(job, new ExtractionActParameters(job.Soldier), false);
        }

        private static BattleCode Take(int peer, BattleOrder o, float now, out Entity soldier, ref string detail)
        {
            soldier = null;
            if (!BattleRules.WellFormed(o)) { return BattleCode.BadOrder; }
            Entity e = Find(o.Soldier);
            if (e == null || !GuestUnits.Contains(e)) { return BattleCode.NotYours; }
            soldier = e;
            if (!PlayersTurn(_world)) { return BattleCode.NotPlayersTurn; }
            if (o.Round != Round(_world)) { return BattleCode.OldTurn; }
            if (!Able(e)) { return BattleCode.NotAble; }
            // The host's pack screen shows the heap at this soldier's feet: walking off would leave it open over the old tile.
            if (Equals(_world.GetSystem<GCInventorySystem>().ActiveSoldier, e)) { return BattleCode.HostInPack; }
            // What the host's box asks (leave the mission, save and quit) must still be so when the host answers.
            if (X2Coop.Session.HostHands.Deciding(_world)) { return BattleCode.HostDeciding; }
            if (_job != null || Acting(e)) { return BattleCode.Busy; }

            var job = new Job { Sequence = o.Sequence, Peer = peer, Order = o, Soldier = e, Since = now };
            string before = Snapshot(e, PickItem(e, o.Item));
            BattleCode code = Start(job, ref detail);
            if (code != BattleCode.None) { return code; }
            job.Before = before;
            _job = job;
            Log.Info("battle: order seq=" + o.Sequence + " " + o.Action + " soldier=" + o.Soldier + " started, " + before);
            return BattleCode.None;
        }

        private static BattleCode Start(Job job, ref string detail)
        {
            Entity e = job.Soldier;
            BattleOrder o = job.Order;
            GCCombatantMetaComponent meta = e.GCCombatantMeta();
            switch (o.Action)
            {
                case BattleAction.Move: return meta.CanMove() ? Move(job) : BattleCode.NotAble;
                case BattleAction.Turn: return meta.CanTurn() ? Turn(job) : BattleCode.NotAble;
                case BattleAction.Crouch: return Stance(job, true, ref detail);
                case BattleAction.Stand: return Stance(job, false, ref detail);
                case BattleAction.Attack: return Attack(job);
                case BattleAction.Reload: return Reload(job, ref detail);
                case BattleAction.Use: return Use(job);
                case BattleAction.Equip: return Equip(job);
                case BattleAction.Reserve: return Reserve(job);
                case BattleAction.Release:
                    if (!e.HasReservedAction()) { return BattleCode.AlreadySo; }
                    e.RemoveReservedAction();
                    return BattleCode.Done;
                case BattleAction.WatchOn: return Overwatch(job, true);
                case BattleAction.WatchOff: return Overwatch(job, false);
                case BattleAction.Focus: return Focus(job, ref detail);
                case BattleAction.Extract: return Extract(job);
                case BattleAction.Carry: return Carry(job, ref detail);
                default: return BattleCode.BadOrder;
            }
        }

        /// <summary>As MovementControlFragment does for a click on a tile.</summary>
        private static BattleCode Move(Job job)
        {
            Entity e = job.Soldier;
            Address to;
            if (!Tile(job.Order, out to)) { return BattleCode.NoPath; }
            Address from = e.Address().value;
            if (to == from) { return BattleCode.AlreadySo; }
            Board board = _world.GetSystem<GCBoardSystem>().Board;
            // As MovementControlFragment.CanMoveOrPlanPath: refused only where the player sees the tile now. Elsewhere the
            // soldier walks as far as it can see, and the answer does not give away what stands there.
            Entity me = Player(_world);
            bool seen = me.FogOfWar().GetValue(to) && me.FieldOfViewAccumulator().GetValue(to);
            if (seen && board.IsAnySet(to, Pathing.BlockingIfNotCrushable) && !e.GCCombatantMeta().CanCrush(e)) { return BattleCode.NoPath; }
            Optional<Path<Position>> path = _world.GetSystem<PathingSystem>().PathPosition(e, from, to, adjacentTo: false,
                ignoreObstaclesInShroud: true, addrToTUCost: default(Optional<Func<Address, float>>), limitToTimeUnits: false);
            if (!path.IsSet || path.Value == null || path.Value.Count <= 1) { return BattleCode.NoPath; }
            // As in the game, a tile out of reach is walked towards for as long as the time units last: the act cuts the path itself.
            if (path.Value.Nodes.Take(2).Sum(n => n.Action == null ? 0f : n.Action.Cost) > e.AvailableTU()) { return BattleCode.NotEnoughTime; }
            return Run(job, new MoveToActParameters(e, to, adjacent: false, ignoreObstaclesInShroud: true, limitPathToNewSightings: true,
                avoidHazards: true), true);
        }

        private static BattleCode Turn(Job job)
        {
            Entity e = job.Soldier;
            Address to, final;
            if (!Tile(job.Order, out to) || to == e.Address().value) { return BattleCode.NoTarget; }
            if (!TurnAct.NeedsToTurnToFace(e, to)) { return BattleCode.AlreadySo; }
            if (e.CostToTurnTo(to) > e.AvailableTU()) { return BattleCode.NotEnoughTime; }
            if (!TurnAct.FindRotateTarget(e, _world.GetSystem<GCBoardSystem>().Board, to, out final)) { return BattleCode.NotEnoughTime; }
            return Run(job, new TurnToActParameters(e, final), false);
        }

        private static BattleCode Stance(Job job, bool crouch, ref string detail)
        {
            Entity e = job.Soldier;
            if (!e.GCCombatantMeta().CanCrouch()) { return BattleCode.NotAble; }
            if (CrouchAct.IsCrouching(e) == crouch) { return BattleCode.AlreadySo; }
            Result can = CrouchAct.CanPerformAction(e);
            if (!can.Succeeded) { detail = can.FormattedMessages ?? string.Empty; return BattleCode.NotEnoughTime; }
            if (!_world.GetSystem<ActionSystem>().CanQueueTurnAction(e)) { return BattleCode.Busy; }
            return Run(job, new CrouchActParameters(e, crouch), false);
        }

        /// <summary>As SelectionFrameFragment does for a click on a target: shoot, throw, hit, heal.</summary>
        private static BattleCode Attack(Job job)
        {
            Entity e = job.Soldier;
            BattleOrder o = job.Order;
            Entity item = PickItem(e, o.Item);
            if (item == null || !Modes(item).Contains(o.Mode)) { return BattleCode.NoSuchMode; }
            job.Item = item;
            if (item.IsDetonator()) { return Detonate(job, item); }
            Entity target;
            Address at;
            if (o.Target != 0)
            {
                // Same answer for a hidden, dead or made-up key, so guessing tells the guest nothing.
                target = Find(o.Target);
                Entity me = Player(_world);
                bool own = target != null && Squad(_world).Contains(target);
                if (target == null || !(own || Visible(me).Contains(target))) { return BattleCode.NoTarget; }
                if (!own && Out(target) && !o.Force) { return BattleCode.NoTarget; } // the game takes only a forced shot at them
                at = target.Address().value;
                if (target.IsCombatantConscious() && !target.IsAnimationIdle()) { return BattleCode.Busy; }
                Type kind = item.Abilities().FindAbility(o.Mode).GetConflictType();
                if (own && kind != typeof(MedikitConflict) && (!o.Force || Equals(target, e))) { return BattleCode.NoTarget; } // no shooting friends by slip
            }
            else if (o.Thing != 0)
            {
                target = Named(o.Thing);
                if (target == null) { return BattleCode.NoTarget; }
                // Of something large, the part that was clicked: chance, cover and where the shot ends all go by it.
                // Walls and doors stand on tile edges, so this is not only about the middle of a tile.
                at = new Address(o.Floor, o.I, o.J, _world.GetSystem<GCBoardSystem>().Board.BoardParam);
                if (!at.isValid || !target.Footprint().value.Contains(at) || !SightSystem.IsAddressDiscoveredBy(Player(_world), at))
                {
                    at = target.HasAddress() ? target.Address().value : target.Footprint().value.First();
                }
            }
            else
            {
                // Also a tile nobody has looked at yet, as in the game: that is what a flare is for.
                if (!Tile(o, out at)) { return BattleCode.NoTarget; }
                target = _world.GetSystem<GCBoardSystem>().Board.GetEntitiesIn(at).FirstOrDefault(x => x.Layer()?.Has(Layer.Floor) ?? false);
                if (target == null) { return BattleCode.NoTarget; }
            }
            Ability ability = item.Abilities().FindAbility(o.Mode);
            BaseConflict c = ability.CreateConflict(e, target, item, o.Mode);
            if (c == null) { return BattleCode.NoSuchMode; }
            c.TargetAddress = at;
            if (!c.IsProperlySetup()) { return BattleCode.NoTarget; }
            c.Compute();
            // The game makes these checks again in Execute; made here they give the guest a plain reason.
            // As the first check in Execute; its second one (FirearmAbility) then refuses while they are kept.
            float have = ConflictResolutionCommand.IsThisAbilityTheReservedAction(e, ability) ? e.TimeUnits().Value : e.AvailableTU();
            if (c.TimeUnits > have) { return BattleCode.NotEnoughTime; }
            if (ability.IsRequiringAmmo() && c is ProjectileConflict && !(c is ThrowingConflict)
                && (!item.HasLoadedAmmo() || item.LoadedAmmo().Value.Shots().Value < ability.GetNumberOfShots())) { return BattleCode.NoAmmo; }
            if ((!o.Force && c.RoundedTrueChanceToHit <= 0f) || (c.IsArc && !c.IsLegalArc)) { return BattleCode.NoLineOfFire; }
            if (!new ReadyConflictCommand(c, o.Force).Execute()) { return BattleCode.GameRefused; }
            job.Act = Acts().FirstOrDefault(a => a is ResolveConflictAct && a.IsRootAct && Equals(a.Actor, e));
            return job.Act != null ? BattleCode.None : BattleCode.GameRefused;
        }

        /// <summary>
        /// As the button of a detonator in hand; what it sets off is the charge the game linked to it. With own
        /// soldiers in the blast the game would ask on this screen, so the guest is told and has to click again.
        /// </summary>
        private static BattleCode Detonate(Job job, Entity item)
        {
            Entity e = job.Soldier;
            string mode = job.Order.Mode;
            Entity charge = _world.GetSystem<InventorySystem>().GetItemsOrPreviewedItemRequestsFromSlot(item).FirstOrDefault();
            if (charge == null || !charge.HasAddress()) { return BattleCode.NoTarget; }
            var c = item.Abilities().FindAbility(mode).CreateConflict(e, charge, item, mode) as DetonateConflict;
            if (c == null) { return BattleCode.NoSuchMode; }
            c.AttackerAddress = e.Address().value;
            c.TargetAddress = charge.Address().value;
            if (!c.IsProperlySetup()) { return BattleCode.NoTarget; }
            if (ExactCost(e, item, mode, e.UnmodifiedTimeUnits().Maximum) > e.AvailableTU()) { return BattleCode.NotEnoughTime; }
            if (!job.Order.Force && c.ExplosionInvolvesOwnUnits(item)) { return BattleCode.FriendsNear; }
            c.ForceDetonation = true;
            return Run(job, new ResolveConflictActParameters(c), true);
        }

        private static BattleCode Reload(Job job, ref string detail)
        {
            Entity e = job.Soldier;
            Entity weapon = PickItem(e, job.Order.Item);
            if (weapon == null || !weapon.IsReloadable()) { return BattleCode.NoSuchMode; }
            job.Item = weapon;
            Entity loaded = weapon.HasLoadedAmmo() ? weapon.LoadedAmmo().Value : null;
            Entity fresh = loaded; // weapons that reload for free refill the magazine they hold
            int id = job.Order.Thing;
            if (id != 0 && !weapon.FreeReload())
            {
                // A magazine of the guest's choice: other ammunition, or one for a weapon that has none in it.
                fresh = _world.EntityManager.IsAlive(id) ? _world.EntityManager.GetEntity(id) : null;
                if (fresh == null || !BattlePack.CanLoad(e, weapon, fresh)) { return BattleCode.NoAmmo; }
            }
            else
            {
                if (loaded == null) { return BattleCode.NoAmmo; }
                if (loaded.Shots().Value >= loaded.Shots().Maximum) { return BattleCode.AlreadySo; }
                int more, less;
                if (!weapon.FreeReload() && !GCWeaponSystem.TryGetAmmoToReload(e, weapon, loaded, out fresh, out more, out less)) { return BattleCode.NoAmmo; }
            }
            Result can = GCWeaponSystem.CanReload(e, weapon, loaded, fresh);
            if (!can.Succeeded)
            {
                detail = can.FormattedMessages ?? string.Empty;
                return weapon.IsReloadable() && weapon.ReloadCost().Value > e.AvailableTU() ? BattleCode.NotEnoughTime
                    : id != 0 && loaded != null ? BattleCode.AlreadySo : BattleCode.GameRefused; // full, and of the same kind
            }
            return Run(job, new ReloadWeaponActParameters(e, weapon, fresh), false);
        }

        /// <summary>
        /// The door or object the guest clicked, by the number it has in the host's game. Units are never
        /// answered for, and neither is anything on ground nobody has seen: the guest must learn nothing by guessing.
        /// </summary>
        private static Entity Named(int id)
        {
            Entity x = _world.EntityManager.IsAlive(id) ? _world.EntityManager.GetEntity(id) : null;
            if (x == null || x.IsMemberOfCombatants() || !x.HasFootprint() || x.Footprint().value.Count == 0) { return null; }
            Entity me = Player(_world);
            return x.Footprint().value.Any(a => SightSystem.IsAddressDiscoveredBy(me, a)) ? x : null;
        }

        /// <summary>As GCItemFragment does for a click on a weapon.</summary>
        private static BattleCode Equip(Job job)
        {
            Entity e = job.Soldier, item = PickItem(e, job.Order.Item);
            if (item == null || !e.WeaponsInHands().Contains(item)) { return BattleCode.NoSuchMode; }
            if (e.HasActiveItem() && Equals(e.ActiveItem().Value, item)) { return BattleCode.AlreadySo; }
            job.Item = item;
            if (item.GCItemMeta().CanBeActiveDualWielded())
            {
                e.LinkToActiveItem(item);
                return BattleCode.Done;
            }
            return item.GCItemMeta().CanBeAnActiveItem() ? Run(job, new SwitchItemActParameters(e, item, null), false) : BattleCode.NoSuchMode;
        }

        /// <summary>As a right click on a fire mode or on the crouch button.</summary>
        private static BattleCode Reserve(Job job)
        {
            Entity e = job.Soldier;
            string mode = job.Order.Mode;
            if (mode == BattleRules.CrouchMode)
            {
                var stance = new CrouchActParameters(e, !CrouchAct.IsCrouching(e));
                e.AddReservedAction(stance.BaseCost, stance.ReserveActionID);
                return BattleCode.Done;
            }
            Entity item = PickItem(e, job.Order.Item);
            if (item == null || !Modes(item).Contains(mode)) { return BattleCode.NoSuchMode; }
            job.Item = item;
            Ability a = item.Abilities().FindAbility(mode);
            e.AddReservedAction(ExactCost(e, item, mode, e.UnmodifiedTimeUnits().Maximum), a.Definition.ID);
            return BattleCode.Done;
        }

        private static BattleCode Overwatch(Job job, bool on)
        {
            Entity item = PickItem(job.Soldier, job.Order.Item);
            if (item == null || !item.HasOverwatchReaction()) { return BattleCode.NoSuchMode; }
            job.Item = item;
            if (item.OverwatchReaction().value == on) { return BattleCode.AlreadySo; }
            item.AddOverwatchReaction(on);
            return BattleCode.Done;
        }

        private static BattleCode Focus(Job job, ref string detail)
        {
            Entity e = job.Soldier;
            Result can = FocusMindAct.CanPerformAction(e);
            if (!can.Succeeded)
            {
                detail = can.FormattedMessages ?? string.Empty;
                return FocusMindAct.CalculateCost(e) > e.AvailableTU() ? BattleCode.NotEnoughTime : BattleCode.NotAble;
            }
            return Run(job, new FocusMindAct.Parameters(e, false, 0), false);
        }

        /// <summary>As InteractItemFragment does for a click on a door or object.</summary>
        private static BattleCode Use(Job job)
        {
            Entity e = job.Soldier;
            List<Entity> near;
            Address at;
            if (job.Order.Thing != 0)
            {
                int id = job.Order.Thing;
                Entity named = Named(id), unit = named == null && _world.EntityManager.IsAlive(id) ? _world.EntityManager.GetEntity(id) : null;
                if (CanBeSentOff(unit)) { named = unit; }
                if (named == null) { return BattleCode.NoTarget; }
                if (!Beside(e, named)) { return BattleCode.TooFar; }
                near = new List<Entity> { named };
                at = named.Footprint().value.First();
            }
            else
            {
                if (!Tile(job.Order, out at) || !SightSystem.IsAddressDiscoveredBy(Player(_world), at)) { return BattleCode.NoTarget; }
                Address low = at - Address.ONE_IJ, high = at + Address.ONE_IJ; // doors stand on tile edges
                near = _world.GetSystem<GCBoardSystem>().Board.GetEntitiesInArea(low, high, circumscribed: false).Distinct().ToList();
            }
            Entity door = near.Where(x => DoorSystem.IsDoor(x) && Beside(e, x))
                .OrderBy(x => x.Footprint().value.Min(a => a.ManhattanSlotDistanceTo(at))).FirstOrDefault();
            if (door != null)
            {
                bool open = door.DoorState().IsInOpenState();
                var data = door.HasGameObject() ? door.GameObject().value.GetComponentInChildren<DoorDataBehaviour>() : null;
                if (!DoorSystem.CanInteract(e, door)
                    || (data != null && (open ? data.closingIsNotAllowed : data.openingIsNotAllowed))) { return BattleCode.GameRefused; }
                return Run(job, new DoorActParameters(e, door, open), false);
            }
            Entity thing = near.FirstOrDefault(x => (!x.IsMemberOfCombatants() || (job.Order.Thing != 0 && CanBeSentOff(x))) && InteractiveItemsSystem.CanInteract(e, x)
                && (!x.HasSwitcher() || x.Switcher().value == Switcher.Untouched));
            if (thing == null) { return BattleCode.NoTarget; }
            if (!InteractItemFragment.CanInteractWithItem(e, thing)) { return BattleCode.NotAble; }
            return Run(job, new InteractItemActParameters(e, thing, InteractItemAct.Type.Interact), false);
        }

        private static bool Beside(Entity soldier, Entity thing)
        {
            Address min, max;
            Address.FindCuboidBounds(thing.Footprint().value, out min, out max);
            return soldier.Address().value.IsWithinCuboid(min - Address.ONE_IJ, max + Address.ONE_IJ);
        }

        private static Entity PickItem(Entity soldier, int key)
        {
            List<Entity> items = Items(soldier);
            if (key == 0) { return items.FirstOrDefault(); }
            Entity e = Find(key);
            return e != null && items.Contains(e) ? e : null;
        }

        private static bool Tile(BattleOrder o, out Address at)
        {
            BoardParam param = _world.GetSystem<GCBoardSystem>().Board.BoardParam;
            at = Address.EMPTY;
            if (!Address.ComputeValidity(o.Floor, o.I, o.J, param)) { return false; }
            at = new Address(o.Floor, o.I, o.J, param);
            return at.isValid && at.addressType == AddressType.Centre;
        }

        /// <summary>Hands the act to the game exactly as its own buttons do.</summary>
        private static BattleCode Run(Job job, EntityActParameters p, bool allowQueueing)
        {
            EntityActCommand command = p.CreateActCommand(userInitiated: true, allowQueueing: allowQueueing);
            _world.HandleEvent(command);
            job.Act = command.GeneratedAct;
            return job.Act != null ? BattleCode.None : BattleCode.GameRefused;
        }

        // ---- results ----

        private static void StepJob(float now)
        {
            Job j = _job;
            if (j == null) { return; }
            BattleCode code;
            string why = string.Empty; // the game's own words: for this log only, they may name things the guest cannot see
            if (!j.Soldier.IsAlive()) { code = BattleCode.Unknown; }
            else if (now - j.Since > JobLimit) { code = BattleCode.Unknown; }
            else if (j.Order.Action == BattleAction.Carry)
            {
                if (now - j.Since < CarryFor || Acting(j.Soldier)) { return; }
                code = BattleCode.Done;
            }
            else if (Acting(j.Soldier) && j.Soldier.IsCombatantConsciousOnBoard()) { return; }
            else
            {
                _job = null; // first of all: whatever goes wrong below must not hold up the turn
                why = j.Act.StopDescription ?? string.Empty;
                // Only some acts set ActWasStarted, so go by the status. "Refused" must mean nothing was spent.
                bool refused = j.Act.Status == ActStatus.Inactive || j.Act.Status == ActStatus.Error;
                code = refused ? (Snapshot(j.Soldier, j.Item) == j.Before ? BattleCode.GameRefused : BattleCode.Stopped)
                    : j.Act.Status == ActStatus.Success && Reached(j) ? BattleCode.Done : BattleCode.Stopped;
            }
            _job = null;
            _nextScan = 0f;
            if (why.Length > 0) { Log.Info("battle: the game says: " + why); }
            Reply(j.Peer, j.Order, code, j.Soldier, j.Item, string.Empty);
        }

        private static bool Reached(Job j)
        {
            if (j.Order.Action != BattleAction.Move) { return true; }
            if (!j.Soldier.HasAddress()) { return false; }
            Address at = j.Soldier.Address().value;
            return at.floor == j.Order.Floor && at.i == j.Order.I && at.j == j.Order.J;
        }

        private static string Snapshot(Entity e, Entity item)
        {
            if (!e.HasAddress()) { return "off the map"; } // taken out of the battle
            Address at = e.Address().value;
            return "at=" + at.floor + "," + at.i + "," + at.j + " facing=" + Facing(e) + " tu=" + (int)e.TimeUnits().Value
                + " ammo=" + Ammo(e, item) + (CrouchAct.IsCrouching(e) ? " crouched" : string.Empty);
        }

        internal static int Ammo(Entity e, Entity item)
        {
            Entity i = item != null && item.IsAlive() ? item : e.HasActiveItem() ? e.ActiveItem().Value : null;
            Entity a = i != null && i.HasLoadedAmmo() ? i.LoadedAmmo().Value : null;
            return a != null && a.HasShots() ? (int)a.Shots().Value : -1;
        }

        private static void Reply(int peer, BattleOrder o, BattleCode code, Entity soldier, Entity item, string detail)
        {
            var msg = new BattleResultMsg
            {
                SessionId = _session, Epoch = o.Epoch, Sequence = o.Sequence, Code = code, Floor = -1, I = -1, J = -1, Time = -1, Ammo = -1,
                Detail = detail.Length > 60 ? detail.Substring(0, 60) : detail,
            };
            bool known = soldier != null && soldier.IsAlive() && soldier.HasAddress();
            if (known)
            {
                Address at = soldier.Address().value;
                msg.Floor = at.floor;
                msg.I = at.i;
                msg.J = at.j;
                msg.Time = (int)soldier.TimeUnits().Value;
                msg.Ammo = Ammo(soldier, item);
            }
            Log.Info("battle: order seq=" + o.Sequence + " " + o.Action + " soldier=" + o.Soldier + " -> " + code
                + (known ? ", " + Snapshot(soldier, item) : string.Empty) + (msg.Detail.Length > 0 ? " (" + msg.Detail + ")" : string.Empty));
            byte[] wire = MsgCodec.Encode(msg);
            if (wire != null) { Send(peer, msg.Type, wire); }
        }

        // ---- ending the turn ----

        internal static void OnReady(int peer, BattleReadyMsg msg)
        {
            if (!HostEnabled || _world == null || peer != Peer() || msg.SessionId != _session || msg.Epoch != _epoch) { return; }
            if (!PlayersTurn(_world) || !Vote.SetGuest(msg.Round, msg.Ready)) { return; }
            Log.Info("battle: guest " + (msg.Ready ? "is" : "is not") + " ready to end round " + msg.Round);
            _nextScan = 0f;
        }

        internal static void Apply(Harmony patcher)
        {
            patcher.Patch(AccessTools.Method(typeof(GroundCombatUIStateSystem), "TryEndTurn"),
                prefix: new HarmonyMethod(typeof(BattleOrders), nameof(BeforeEndTurn)));
        }

        /// <summary>The mission of this battle has ended: its last scenes and the result screen are all that is left.</summary>
        internal static bool MissionOver(World w)
        {
            if (w.FindTagged(GroundCombatConstants.MISSION_CONCLUDING_TAG) != null) { return true; }
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            return logic != null && EndReport != null && ((Optional<MissionEndReport>)EndReport.GetValue(logic)).IsSet;
        }

        /// <summary>
        /// Every way the player can end the turn comes through TryEndTurn. With a guest who still has
        /// soldiers to move, the host's click only says the host is ready.
        /// </summary>
        private static bool BeforeEndTurn(GroundCombatUIStateSystem __instance, World world, ref bool __result)
        {
            try
            {
                if (_passing || !HostEnabled || _world == null || !ReferenceEquals(world, _world) || !TurnOpen(__instance)) { return true; }
                if (EndReport == null || MissionOver(_world)) { return true; } // nobody waits
                if (_job == null && (Vote.Guest || !GuestCanAct())) { return true; }
                __result = false;
                if (!Vote.Host)
                {
                    Vote.SetHost(true);
                    _nextScan = 0f;
                    Log.Info("battle: host is ready to end round " + Vote.Round + ", waiting for the guest");
                }
                float now = Time.realtimeSinceStartup;
                if (now >= _nextWaitToast)
                {
                    _nextWaitToast = now + 2f;
                    _world.QueueEvent(new ShowToastCommand(BattleWords.HostWaits, Constants.DEFAULT_TOAST_LIFETIME));
                }
                return false;
            }
            catch (Exception ex)
            {
                Log.Exception("battle end-turn", ex);
                return true; // never trap the host in a turn
            }
        }

        /// <summary>
        /// The host's own order goes to the game. After End turn it means the host plays on; without this the turn
        /// ended under its hands as soon as the guest was ready. The guest's orders do the same for the guest.
        /// </summary>
        internal static void HostOrdered(EntityActCommand c)
        {
            try
            {
                if (!Vote.Host || _ordering || _world == null || c == null || !c.UserInitiated || c.Parameters == null) { return; }
                // The game gives these two by itself as well: the next weapon after a throw, a scanner that looks round.
                if (c.Parameters is SwitchItemActParameters || c.Parameters is TurnToActParameters) { return; }
                Entity e = c.Parameters.Actor;
                if (e == null || !ReferenceEquals(e.World, _world) || GuestCommands(e) || !PlayersTurn(_world) || !Able(e)) { return; }
                if (!Vote.HostOrdered()) { return; }
                _nextScan = 0f;
                Log.Info("battle: the host plays on, its end of round " + Vote.Round + " is taken back");
                _world.QueueEvent(new ShowToastCommand(BattleWords.HostPlaysOn, Constants.DEFAULT_TOAST_LIFETIME));
            }
            catch (Exception ex) { Log.Exception("battle host-ordered", ex); }
        }

        /// <summary>
        /// The guest no longer sees this battle, so all soldiers are the host's. An End turn that waited for the guest
        /// is taken back: the guest's soldiers may still have something to do.
        /// </summary>
        internal static void GuestBlind(World w, bool left)
        {
            try
            {
                if (_world != null) { Vote.SetHost(false); _nextScan = 0f; }
                if (MissionOver(w)) { return; }
                // Not on _world: orders are not open yet while the soldiers are being placed.
                w.QueueEvent(new ShowToastCommand(BattleWords.Alone(left, HostEnabled), Constants.DEFAULT_TOAST_LIFETIME));
            }
            catch (Exception ex) { Log.Exception("battle guest-blind", ex); }
        }

        /// <summary>The host changes its mind, or ends the turn without waiting.</summary>
        internal static void HostReady(bool ready) { if (_world != null) { Vote.SetHost(ready); _nextScan = 0f; } }

        internal static bool EndTurnNow() { return _world != null && EndTurn(_world); }

        private static bool EndTurn(World w)
        {
            _passing = true;
            try
            {
                bool ended = w.GetSystem<GroundCombatUIStateSystem>().TryEndTurn(w, Player(w)); // false while anything is still moving
                if (ended) { Log.Info("battle: round " + Round(w) + " ended"); Vote.SetHost(false); }
                return ended;
            }
            finally { _passing = false; }
        }

        // ---- sending ----

        private static int Peer()
        {
#if X2COOP_PROBES
            if (BattleProbe.Fake) { return BattleProbe.FakePeer; }
#endif
            return X2Coop.Session.SessionHost.GuestPeerId;
        }

        private static Guid Session(Runtime.Runner r)
        {
#if X2COOP_PROBES
            if (BattleProbe.Fake) { return BattleProbe.FakeSession; }
#endif
            return r.SessionId;
        }

        private static bool Send(int peer, MsgType type, byte[] wire)
        {
#if X2COOP_PROBES
            if (BattleProbe.Fake) { BattleProbe.Receive(wire); return true; }
#endif
            return _runner != null && _runner.Transport != null
                && _runner.Transport.Send(peer, MsgCodec.ChannelFor(type), wire, 0, wire.Length, MsgCodec.DeliveryFor(type));
        }
    }
}
