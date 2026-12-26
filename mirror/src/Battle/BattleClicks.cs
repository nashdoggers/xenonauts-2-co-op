using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using Common.Boards.System;
using Common.Components;
using GroundCombat.Systems;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts.Common.Components;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Boards.Natures;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.UI.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Guest side of commanding soldiers in the battle itself. The game's own screen does the selecting,
    /// path preview, hit chance and cursor on the guest's copy. When a click would start something, the
    /// game hands the battle a finished command; here that command is read, turned into an order for the
    /// host, and dropped. So the guest's copy only ever changes when the host's answer arrives.
    /// </summary>
    internal static class BattleClicks
    {
        private const float NoteFor = 4f, CheckEvery = 0.25f;
        private const string OnlyHost = "Only the host can do that in a battle.", NoLink = "No connection to the host right now.";

        private static readonly OrderQueue Queue = new OrderQueue();
        private static bool _on, _hooked, _again, _inside, _forced;
        private static bool _had;         // commanded the battle on screen, until the host stops that or another copy is loaded
        private static bool _cut;         // commanding when the connection was lost, waiting for it to come back
        private static int _running;      // the soldier whose order the host has
        private static int _blast;        // the soldier who may set off a charge near friends with the next click
        private static float _blastUntil;
        private static int _round = -1;
        private static float _nextCheck, _noteUntil;
        private static string _note;

        /// <summary>The guest is watching a battle in which the host takes its orders.</summary>
        internal static bool Commanding { get { return _on; } }

        /// <summary>Orders clicked but not sent yet.</summary>
        internal static int Queued { get { return Queue.Count; } }

        private static World Battle { get { return SaveReceiver.MirrorWorld; } }

        // ---- every frame ----

        internal static void Tick()
        {
            BattleSquadMsg s = BattleRequests.Squad;
            bool watching = BattleMirror.Watching, on = watching && s != null;
            if (!_hooked) { _hooked = true; BattleRequests.Answered += OnAnswer; }
            // A download that is cut off gives this same battle back, so a download does not end it.
            _had = on || (_had && (watching ? Rejoin.Busy : BattleWatch.IsBattle(SaveReceiver.OldCopy)));
            _cut = _had && !on && watching;
            if (on != _on)
            {
                _on = on;
                _round = -1;
                Queue.Clear();
                Log.Info("battle-clicks: " + (on ? "the guest can command in the battle" : _cut ? "off until the connection is back" : "off"));
            }
            BattlePackView.Tick();
            float now = Time.realtimeSinceStartup;
            if (!on)
            {
                // No orders without the host, but the guest may still look around its copy of the battle.
                if (!_cut) { BattleView.Set(false, null); }
                else if (now >= _nextCheck) { _nextCheck = now + CheckEvery; BattleView.Set(true, Battle); }
                return;
            }
            if (now < _nextCheck && !_again) { return; }
            _nextCheck = now + CheckEvery;
            World w = Battle;
            BattleView.Set(true, w);
            // An answer sends the next order at once, so what is left here lost its answer or its turn.
            if (Queue.Count > 0 && (!BattleRequests.Waiting || !s.PlayersTurn)) { Queue.Clear(); }
            if (!s.PlayersTurn) { return; }
            if (_round != s.Round) { _round = s.Round; NewRound(w); }
            KeepSelection(w);
            KeepButtons(w);
        }

        private static Entity _shown;
        private static string _shownItems;

        /// <summary>
        /// The game draws a soldier's buttons when a hand slot changes. Here a new item reaches the slot before its
        /// abilities and what is linked to it (a detonator and its charge, which must lie somewhere), so the buttons are drawn again when those come.
        /// </summary>
        private static void KeepButtons(World w)
        {
            Entity me = BattleOrders.Player(w);
            Entity now = me != null && me.HasSelectedCombatant() ? me.SelectedCombatant().Value : null;
            if (now == null || !now.IsAlive()) { _shown = null; return; }
            string items = string.Join(" ", BattleOrders.Items(now).Select(i => i.ID + ":" + (i.HasAbilities() ? i.Abilities().Count : 0)
                + ":" + (i.HasInventory() ? string.Join(",", i.Inventory().Select(x => x.ID + (x.HasAddress() ? "+" : "-")).ToArray()) : "")).ToArray());
            bool same = Equals(_shown, now), changed = _shownItems != items;
            _shown = now;
            _shownItems = items;
            if (!same || !changed) { return; }
            GCPlayerControlElement screen = UnityEngine.Object.FindObjectOfType<GCPlayerControlElement>();
            Log.Info("battle-clicks: the soldier's buttons are drawn again (" + items + ")" + (screen == null ? ", no screen" : string.Empty));
            if (screen != null) { screen.RefreshActor(); }
        }

        /// <summary>"Done" is the guest's own mark; the host never hears of it, so it is wiped here.</summary>
        private static void NewRound(World w)
        {
            foreach (BattleSoldier x in BattleRequests.Squad.Soldiers)
            {
                Entity e = Local(w, x.Id);
                if (e != null && e.HasTurnStatus() && e.TurnStatus().value == TurnStatusComponent.Type.Finished)
                {
                    e.AddTurnStatus(TurnStatusComponent.Type.Unused);
                }
            }
        }

        /// <summary>One of the guest's own soldiers is selected whenever there is one who can act.</summary>
        private static void KeepSelection(World w)
        {
            Entity me = BattleOrders.Player(w);
            if (me == null) { return; }
            Entity now = me.HasSelectedCombatant() ? me.SelectedCombatant().Value : null;
            BattleSoldier s;
            bool mine = Soldier(now, out s) && s.Yours;
            bool again = _again;
            _again = false;
            if (mine && s.Able)
            {
                // A refused portrait stays lit unless the right one is lit again.
                if (again) { me.LinkToSelectedCombatant(now); }
                return;
            }
            Entity next = BattleRequests.Squad.Soldiers.Where(x => x.Yours && x.Able).Select(x => Local(w, x.Id)).FirstOrDefault(x => x != null);
            if (next != null) { me.LinkToSelectedCombatant(next); }
        }

        // ---- names for the same thing on both PCs ----

        internal static Entity Local(World w, int hostId)
        {
            Replication.EntityIdMap map = Replication.StateApplier.Map; // none while a fresh copy is on its way
            int id = map == null ? -1 : map.GuestIdLive(hostId);
            return id >= 0 && w.EntityManager.IsAlive(id) ? w.EntityManager.GetEntity(id) : null;
        }

        private static int HostId(Entity e)
        {
            Replication.EntityIdMap map = Replication.StateApplier.Map;
            return map == null || e == null || !e.IsAlive() ? -1 : map.HostIdLive(e.ID);
        }

        private static bool Soldier(Entity e, out BattleSoldier found)
        {
            found = default(BattleSoldier);
            int id = HostId(e);
            BattleSquadMsg s = BattleRequests.Squad;
            if (id < 0 || s == null) { return false; }
            foreach (BattleSoldier x in s.Soldiers) { if (x.Id == id) { found = x; return true; } }
            return false;
        }

        private static bool Mine(Entity e)
        {
            BattleSoldier s;
            return Soldier(e, out s) && s.Yours;
        }

        private static int ItemKey(BattleSoldier s, Entity item)
        {
            int id = HostId(item);
            foreach (BattleItem x in s.Items) { if (id >= 0 && x.Id == id) { return x.Key; } }
            return 0;
        }

        // ---- giving orders ----

        internal static bool Give(params BattleOrder[] orders)
        {
            if (!Queue.Add(orders))
            {
                Say("The host is still busy with your last orders.");
                return false;
            }
            SendNext();
            return true;
        }

        private static void SendNext()
        {
            BattleOrder o;
            if (BattleRequests.Waiting || !Queue.Next(out o)) { return; }
            _running = o.Soldier;
            if (BattleRequests.Ask(o)) { return; }
            Say(BattleRequests.Text ?? "The order could not be sent.");
            Queue.Clear();
        }

        private static void OnAnswer(BattleResultMsg msg)
        {
            if (!_on) { return; }
            if (msg.Code == BattleCode.FriendsNear) { _blast = _running; _blastUntil = Time.realtimeSinceStartup + 10f; }
            if (!OrderQueue.GoesOn(msg.Code)) { Say(BattleRequests.Say(msg.Code)); }
            Queue.Answered(_running, msg.Code);
            SendNext();
        }

        // ---- what the player reads ----

        internal static void Say(string text)
        {
            _note = text;
            _noteUntil = Time.realtimeSinceStartup + NoteFor;
            Log.Info("battle-clicks: told the player: " + text);
        }

        /// <summary>One line for the guest, or null when there is nothing to say.</summary>
        internal static string Line
        {
            get
            {
                if (_note != null && Time.realtimeSinceStartup < _noteUntil && BattleMirror.Watching) { return _note; }
                BattleSquadMsg s = BattleRequests.Squad;
                if (!_on || s == null || UI.CoopPanel.HostLeavesBattle) { return null; }
                return BattleWords.Status(s, BattleRequests.Waiting, Queue.Count);
            }
        }

        // ---- the game's commands ----

        /// <summary>
        /// The game wants to start <paramref name="command"/> on the guest. It never will: it becomes an
        /// order, or a sentence that says why not. Commands no player gave (camera moves, a hit soldier ducking) pass in silence.
        /// </summary>
        internal static void Act(EntityActCommand command)
        {
            if (!(_on || _cut) || command == null || command.Parameters == null) { return; }
            EntityActParameters p = command.Parameters;
            if (p is ObservedActParameter || !command.UserInitiated) { return; }
            if (_cut) { Say(NoLink); return; }
            try { Translate(p); }
            catch (Exception ex)
            {
                Log.Exception("battle-clicks " + p.GetType().Name, ex);
                Say("That did not work. Try the Battle buttons in the F6 panel.");
            }
        }

        private static void Translate(EntityActParameters p)
        {
            BattleSoldier s;
            if (!MayOrder(p.Actor, out s)) { return; }
            var o = new BattleOrder { Soldier = s.Key };
            if (p is MoveToActParameters)
            {
                var to = ((MoveToActParameters)p).Target;
                Address at = to.IsX ? to.X.Destination : to.Y.Nodes.Last().Address;
                Give(At(o, BattleAction.Move, at));
            }
            else if (p is TurnToActParameters)
            {
                var to = ((TurnToActParameters)p).Target;
                Address from = p.Actor.Address().value;
                Address step = to.IsX ? to.X.ToBoardSpace() : to.Y - from;
                int way = BattleRules.Octant(step.i, step.j);
                if (way >= 0) { Give(At(o, BattleAction.Turn, from + BattleOrders.Around[way] * 2)); }
            }
            else if (p is CrouchActParameters)
            {
                o.Action = ((CrouchActParameters)p).Crouch ? BattleAction.Crouch : BattleAction.Stand;
                Give(o);
            }
            else if (p is ReloadWeaponActParameters)
            {
                var r = (ReloadWeaponActParameters)p;
                Entity inside = BattlePack.Magazine(r.Weapon);
                // The plain reload button leaves the choice to the host; the extra ones name another kind of ammunition.
                if (r.Ammo != null && !Equals(r.Ammo, inside) && (inside == null || !Equals(inside.Name(), r.Ammo.Name()))) { o.Thing = Math.Max(0, HostId(r.Ammo)); }
                GiveItem(o, BattleAction.Reload, s, r.Weapon);
            }
            else if (p is SwitchItemActParameters) { GiveItem(o, BattleAction.Equip, s, ((SwitchItemActParameters)p).Item); }
            else if (p is DoorActParameters) { GiveUse(o, ((DoorActParameters)p).Door); }
            else if (p is InteractItemActParameters) { GiveUse(o, ((InteractItemActParameters)p).Item); }
            else if (p is ResolveConflictActParameters) { GiveAttack(o, s, ((ResolveConflictActParameters)p).Conflict); }
            else if (p is FocusMindAct.Parameters)
            {
                o.Action = BattleAction.Focus;
                Give(o);
            }
            else if (p is ExtractionActParameters)
            {
                if (BattleRequests.Asking(BattleAction.Extract, s.Key)) { return; } // a second click
                o.Action = BattleAction.Extract;
                Give(o);
            }
            else { Say(OnlyHost); }
        }

        private static bool MayOrder(Entity actor, out BattleSoldier s)
        {
            if (!Soldier(actor, out s) || !s.Yours) { Say(_cut ? NoLink : "The host commands that soldier."); return false; }
            if (!BattleRequests.Squad.PlayersTurn) { Say("It is not your turn."); return false; }
            return true;
        }

        private static BattleOrder At(BattleOrder o, BattleAction action, Address at)
        {
            o.Action = action;
            o.Floor = at.floor;
            o.I = at.i;
            o.J = at.j;
            return o;
        }

        private static void GiveItem(BattleOrder o, BattleAction action, BattleSoldier s, Entity item)
        {
            o.Action = action;
            o.Item = ItemKey(s, item);
            if (o.Item == 0) { Say("The soldier has to hold it, or carry it on the belt."); return; }
            Give(o);
        }

        private static void GiveUse(BattleOrder o, Entity thing)
        {
            o.Action = BattleAction.Use;
            o.Thing = HostId(thing);
            if (o.Thing <= 0) { Say("The host does not know that object."); return; }
            Give(o);
        }

        private static void GiveAttack(BattleOrder o, BattleSoldier s, BaseConflict c)
        {
            o.Action = BattleAction.Attack;
            o.Mode = c.AbilityKey;
            bool detonator = c is DetonateConflict;
            o.Force = _forced || (detonator && s.Key == _blast && Time.realtimeSinceStartup < _blastUntil);
            if (detonator) { _blast = 0; }
            o.Item = ItemKey(s, c.AbilitySource);
            if (o.Item == 0) { Say("The soldier has to hold it, or carry it on the belt."); return; }
            int id = HostId(c.Target);
            BattleSoldier friend;
            if (Soldier(c.Target, out friend)) { o.Target = friend.Key; }
            else if (c.Target != null && c.Target.IsMemberOfCombatants())
            {
                foreach (BattleTarget t in BattleRequests.Squad.Targets) { if (id >= 0 && t.Id == id) { o.Target = t.Key; } }
                if (o.Target == 0) { Say(BattleRequests.Say(BattleCode.NoTarget)); return; }
            }
            else if (c.Target == null || id <= 0 || (c.Target.Layer()?.Has(Layer.Floor) ?? false)) { o = At(o, BattleAction.Attack, c.TargetAddress); }
            else
            {
                o = At(o, BattleAction.Attack, c.TargetAddress); // which part of it was clicked
                o.Thing = id;
            }
            // "Walk there and shoot" is one click but two orders: if the walk is cut short, the shot is dropped.
            Address stand = c.AttackerAddress, now = c.Attacker.Address().value;
            if (stand.isValid && stand != now) { Give(At(new BattleOrder { Soldier = s.Key }, BattleAction.Move, stand), o); }
            else { Give(o); }
        }

        // ---- the end of the turn ----

        /// <summary>The game asks this before it offers to end the turn.</summary>
        internal static bool MayEndTurn
        {
            get { return _on && BattleRequests.Squad.PlayersTurn && !BattleRequests.Waiting && Queue.Count == 0; }
        }

        private static bool EndTurnPrefix(GroundCombatUIStateSystem __instance, ref bool __result)
        {
            if (!Here(__instance.World)) { return true; }
            __result = false;
            if (!_on) { Say(_cut ? NoLink : "Only the host can end the turn."); return false; }
            BattleSquadMsg s = BattleRequests.Squad;
            if (!s.PlayersTurn) { Say("It is not your turn."); return false; }
            if (!MayEndTurn) { Say("Wait until your last order is done."); return false; }
            BattleRequests.Ready(!s.GuestReady); // pressed again: still playing
            return false;
        }

        // ---- what the battle screen changes without a command ----

        private static bool Here(World w) { return BattleMirror.Held(w); }

        // The player did this in the battle on screen; not the host's data coming in, not the game's own set-up.
        private static bool Clicked(Entity e)
        {
            return _on && !Replication.StateApplier.InScope && GuestScreens.Scratch == 0 && ReferenceEquals(e.World, Battle);
        }

        private static bool SelectPrefix(Entity __instance, Entity __0, ref Entity __result)
        {
            if (!Clicked(__instance))
            {
                if (!BattleOrders.HostMayNotSelect(__0)) { return true; }
                __result = __instance;
                return false;
            }
            if (__0 == null || Mine(__0)) { return true; }
            Say("The host commands that soldier.");
            _again = true;
            __result = __instance;
            return false;
        }

        /// <summary>The game lights the selected soldier's portrait again by a task, which the firewall refuses here.</summary>
        private static void PortraitPostfix(GCControlledActorController __instance, bool __0)
        {
            if (_on && __0 && __instance.Target != null && __instance.Target.IsCombatantDead()) { _again = true; }
        }

        /// <summary>
        /// The guest's own selection stays on a soldier the host has just extracted. Nobody controls that soldier any
        /// more, and the game's check for it threw and took the other portraits with it.
        /// </summary>
        private static bool LitPrefix(Entity __0) { return __0 == null || __0.HasController(); }

        private static bool HoldPrefix(Entity __instance, Entity __0, ref Entity __result)
        {
            if (!Clicked(__instance)) { return true; }
            __result = __instance;
            BattleSoldier s;
            if (MayOrder(__instance, out s)) { GiveItem(new BattleOrder { Soldier = s.Key }, BattleAction.Equip, s, __0); }
            return false;
        }

        private static bool OverwatchPrefix(Entity __instance, bool __0, ref Entity __result)
        {
            if (!Clicked(__instance)) { return true; }
            __result = __instance;
            Entity me = BattleOrders.Player(__instance.World);
            BattleSoldier s;
            if (me != null && me.HasSelectedCombatant() && MayOrder(me.SelectedCombatant().Value, out s))
            {
                GiveItem(new BattleOrder { Soldier = s.Key }, __0 ? BattleAction.WatchOn : BattleAction.WatchOff, s, __instance);
            }
            return false;
        }

        /// <summary>A right click on a button keeps time units for it, or stops keeping them.</summary>
        private static bool ReservePrefix(GCOperationButtonController __instance)
        {
            var r = __instance.Target == null ? null : __instance.Target.Parameters as ICanReserveTimeUnit;
            if (!_on) { return r == null || !BattleOrders.HostMayNot(r.Actor, true, true); }
            BattleSoldier s;
            if (r == null || !MayOrder(r.Actor, out s)) { return false; }
            var o = new BattleOrder { Soldier = s.Key, Action = BattleAction.Release };
            if (r.Actor.HasReservedAction() && r.Actor.ReservedAction().actionID == r.ReserveActionID) { Give(o); return false; }
            var fire = r as ConflictResolutionCommand;
            if (fire != null)
            {
                o.Mode = fire.Conflict.AbilityKey;
                GiveItem(o, BattleAction.Reserve, s, fire.Conflict.AbilitySource);
            }
            else if (r is CrouchActParameters)
            {
                o.Action = BattleAction.Reserve;
                o.Mode = BattleRules.CrouchMode;
                Give(o);
            }
            else { Say(OnlyHost); }
            return false;
        }

        /// <summary>Tab, "next soldier" and the End Turn button step over the other player's soldiers, on both PCs.</summary>
        private static void NextPostfix(object[] __args, MethodBase __originalMethod, ref Optional<Entity> __result)
        {
            var player = __args[0] as Entity;
            if (_inside || player == null) { return; }
            Func<Entity, bool> skip = Clicked(player) ? (Func<Entity, bool>)(e => !Mine(e)) : BattleOrders.GuestCommands;
            _inside = true;
            try
            {
                var seen = new HashSet<Entity>();
                while (__result.IsSet && skip(__result.Value))
                {
                    if (!seen.Add(__result.Value)) { __result = default(Optional<Entity>); return; }
                    __args[1] = __result;
                    __result = (Optional<Entity>)__originalMethod.Invoke(null, __args);
                }
            }
            catch (Exception ex) { Log.Exception("battle-clicks next soldier", ex); }
            finally { _inside = false; }
        }

        // The command that reaches the battle no longer says that the player insisted on a hopeless shot.
        private static readonly MethodInfo ForcedMode = AccessTools.PropertyGetter(typeof(ConflictResolutionCommand), "ForcedFireMode");

        private static void ForcedPrefix(ConflictResolutionCommand __instance)
        {
            _forced = _on && ForcedMode != null && (bool)ForcedMode.Invoke(__instance, null);
        }

        private static void ForcedFinalizer() { _forced = false; }

        // ---- things only the host does ----

        private static bool InventoryPrefix(GroundCombatUIStateSystem __instance, DisplayInventoryOperationRequest __0)
        {
            if (__0 == null || !__0.Display) { return true; }
            Entity who = __0.Actor.IsSet ? __0.Actor.Value : null;
            if (!Here(__instance.World)) { return !BattleOrders.HostMayNot(who, true, true); }
            BattleSoldier s;
            if (MayOrder(who, out s)) { BattlePackView.Toggle(who); }
            return false;
        }

        /// <summary>The game's button works once: it unhooks itself, sure of its success. Here the host may still say no.</summary>
        private static void ExtractPostfix(GCControlledActorController __instance, MethodBase __originalMethod)
        {
            if (!_on || !BattleMirror.Watching || __instance.Extract == null) { return; }
            var again = (UnityAction<PointerEventData>)Delegate.CreateDelegate(typeof(UnityAction<PointerEventData>), __instance, (MethodInfo)__originalMethod);
            __instance.Extract.onLeftClick.RemoveListener(again); // never twice
            __instance.Extract.onLeftClick.AddListener(again);
        }

        private static readonly MethodInfo CloseAbort = AccessTools.Method(typeof(AbortMissionElement), "OnCancelClick");

        private static bool AbortPrefix(AbortMissionElement __instance)
        {
            if (!BattleMirror.Watching) { return true; }
            Say("Only the host can abort the mission.");
            if (CloseAbort != null) { CloseAbort.Invoke(__instance, null); }
            return false;
        }

        /// <summary>
        /// The selected soldier walks for the guest. The game asks its own acts whether a soldier is busy; here the
        /// walk runs on the host, so a click would plan a new path instead of counting towards the double click that stops it.
        /// </summary>
        private static bool SelectedWalks()
        {
            Entity me = _on && Battle != null ? BattleOrders.Player(Battle) : null;
            BattleSoldier s;
            return me != null && me.HasSelectedCombatant() && Soldier(me.SelectedCombatant().Value, out s) && BattleRequests.Walking(s.Key);
        }

        private static bool PathClickPrefix(ref bool __result)
        {
            if (!SelectedWalks()) { return true; }
            __result = false;
            return false;
        }

        private static void BusyPostfix(ref bool __result) { if (SelectedWalks()) { __result = true; } }

        /// <summary>The pack window may stay open for this soldier.</summary>
        internal static bool MayPack(Entity soldier)
        {
            BattleSoldier s;
            return Soldier(soldier, out s) && s.Yours && s.Able;
        }

        /// <summary>From the pack window: this item, to that place.</summary>
        internal static void Carry(Entity soldier, Entity item, string place)
        {
            BattleSoldier s;
            if (!MayOrder(soldier, out s)) { return; }
            int id = HostId(item);
            if (id <= 0) { Say("The host does not know that item."); return; }
            Give(new BattleOrder { Soldier = s.Key, Action = BattleAction.Carry, Thing = id, Mode = place });
        }

        /// <summary>The pack window's "Load": this magazine into the weapon in hand.</summary>
        internal static void Load(Entity soldier, Entity weapon, Entity magazine)
        {
            BattleSoldier s;
            if (weapon == null || !MayOrder(soldier, out s)) { return; }
            int id = HostId(magazine);
            if (id <= 0) { Say("The host does not know that item."); return; }
            GiveItem(new BattleOrder { Soldier = s.Key, Thing = id }, BattleAction.Reload, s, weapon);
        }

        /// <summary>A double click while the soldier walks. What was to follow the walk is dropped when it answers "stopped".</summary>
        private static void StopClicked(Entity soldier)
        {
            BattleSoldier s;
            if (!Soldier(soldier, out s) || !s.Yours || !BattleRequests.Waiting) { return; }
            Say(BattleRequests.StopWalk(s.Key) ? "Stopping..." : "The host already has that order. It cannot be stopped.");
        }

        /// <summary>BattleMirror refused one of the calls that never reach <see cref="Act"/>.</summary>
        internal static void Refused(string method, object first)
        {
            var stop = first as AttemptAbortAllActsOfActorCommand;
            if (method == "AbortAllActsOfActor") { if (_on && stop != null && stop.UserInitiated) { StopClicked(stop.Actor); } }
            else if (method == "DeployActor" || method == "PlayerPassDeployment") { Say("The host places the soldiers and starts the battle."); }
        }

        // ---- hooks ----

        internal static void Apply(Harmony patcher)
        {
            Patch(patcher, typeof(GroundCombatUIStateSystem), "TryEndTurn", nameof(EndTurnPrefix));
            Patch(patcher, typeof(GroundCombatUIStateSystem), "ShowInventoryUI", nameof(InventoryPrefix));
            Patch(patcher, typeof(GCControlledActorController), "ExtractSoldier", null, nameof(ExtractPostfix));
            Patch(patcher, typeof(GCControlledActorController), "ToggleChangedValue", null, nameof(PortraitPostfix));
            Patch(patcher, typeof(GCControlledActorController), "SelectorUpdate", nameof(LitPrefix));
            Patch(patcher, typeof(AbortMissionElement), "OnAbortMissionClick", nameof(AbortPrefix));
            Patch(patcher, typeof(GCOperationButtonController), "OnRightButtonClicked", nameof(ReservePrefix));
            // The battle's own kind of Entity replaces these, so hooks on Entity itself would never run.
            Patch(patcher, typeof(GlobalEntity), "LinkToSelectedCombatant", nameof(SelectPrefix));
            Patch(patcher, typeof(GlobalEntity), "LinkToActiveItem", nameof(HoldPrefix));
            Patch(patcher, typeof(GlobalEntity), "AddOverwatchReaction", nameof(OverwatchPrefix));
            Patch(patcher, typeof(MovementControlFragment), "LeftMouseButtonClick", nameof(PathClickPrefix));
            Patch(patcher, typeof(MovementControlFragment), "ActorIsBusyRunningAround", null, nameof(BusyPostfix));
            Patch(patcher, typeof(ConflictResolutionCommand), "Execute", nameof(ForcedPrefix), null, nameof(ForcedFinalizer));
            Patch(patcher, typeof(CombatantTurnStatusSystem), "FindNextUnfinishedTurnCombatant", null, nameof(NextPostfix));
            try { BattleView.Apply(patcher); }
            catch (Exception ex) { Log.Exception("battle-view patch", ex); }
        }

        private static void Patch(Harmony patcher, Type type, string name, string prefix, string postfix = null, string finalizer = null)
        {
            try
            {
                MethodInfo m = AccessTools.DeclaredMethod(type, name);
                if (m == null) { Log.Warn("battle-clicks: method not found " + type.Name + "." + name); return; }
                patcher.Patch(m, Hook(prefix), Hook(postfix), null, Hook(finalizer));
            }
            catch (Exception ex) { Log.Exception("battle-clicks patch " + name, ex); }
        }

        private static HarmonyMethod Hook(string name) { return name == null ? null : new HarmonyMethod(typeof(BattleClicks), name); }
    }
}
