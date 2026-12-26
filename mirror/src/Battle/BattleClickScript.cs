#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using Common.Boards.System;
using Common.Components;
using Common.Input;
using Common.Input.DataStructures;
using Common.Picking;
using GroundCombat.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Picking;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.UI.Fragments;
using Xenonauts.GroundCombat.UI.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.Common.Components.Item;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only (-x2coop.battleClicks=1 with battleProbeNet). The guest's side of a test that
    /// plays through the game's own battle screen: made-up mouse reports go to the real click handlers
    /// and real buttons are pressed. After each step the guest's copy is compared with the list the host
    /// sends, so a step only counts when both PCs agree on what happened.
    /// </summary>
    internal static partial class BattleClickScript
    {
        private static BattleSquadMsg S { get { return BattleRequests.Squad; } }
        private static World W { get { return SaveReceiver.MirrorWorld; } }

        internal static IEnumerable<bool> RunGuest()
        {
            if (Fixes) { foreach (bool b in RunGuestFixes()) { yield return b; } yield break; }
            float from = Time.realtimeSinceStartup;
            while (!(BattleClicks.Commanding && S != null && S.PlayersTurn && Ui() == "PlayerControl"))
            {
                if (Time.realtimeSinceStartup - from > 270f)
                {
                    Check("the guest is in the battle and may give orders", false, "watching=" + BattleMirror.Watching + " list=" + (S != null) + " ui=" + Ui());
                    yield break;
                }
                yield return true;
            }
            foreach (bool b in Wait(3f)) { yield return b; }
            List<BattleSoldier> mine = S.Soldiers.Where(s => s.Yours && s.Able).ToList();
            Check("the guest is in the battle and may give orders", mine.Count > 0, mine.Count + " of " + S.Soldiers.Length + " soldiers, line: " + BattleClicks.Line);
            if (mine.Count == 0) { yield break; }
            if (Scenes) { foreach (bool b in RunGuestScenes()) { yield return b; } yield break; }
            Check("one of the guest's soldiers is selected at the start", Mine(Selected()), Name(Selected()));

            // ---- selecting ----
            BattleSoldier me = mine.FirstOrDefault(s => s.Items.Any(i => i.Ammo > 0));
            if (me.Key == 0) { me = mine[0]; }
            Entity body = Body(me.Key);
            if (mine.Count > 1)
            {
                Player().LinkToSelectedCombatant(Body(mine.First(s => s.Key != me.Key).Key));
                yield return true;
            }
            Pick(GCPickingReport.Context.Select, body, body.Address().value, false);
            yield return true;
            Check("a click on a soldier selects it", Equals(Selected(), body), Name(Selected()));
            BattleSoldier his = S.Soldiers.FirstOrDefault(s => !s.Yours);
            if (his.Key != 0)
            {
                Entity other = Body(his.Key);
                Pick(GCPickingReport.Context.Select, other, other.Address().value, false);
                foreach (bool b in Wait(0.5f)) { yield return b; }
                Check("refused: selecting the host's soldier", Equals(Selected(), body), Name(Selected()) + ", told: " + BattleClicks.Line);
            }
            Entity next = null;
            for (int n = 0; n < 6; n++)
            {
                Optional<Entity> to = CombatantTurnStatusSystem.CycleToNextUnfinishedTurnCombatant(Player(), Selected(), 0, 0);
                next = to.IsSet ? to.Value : null;
                if (next == null || !Mine(next)) { break; }
            }
            Check("Tab stays with the guest's soldiers", (next == null || Mine(next)) && Mine(Selected()), Name(Selected()));
            Player().LinkToSelectedCombatant(body);
            foreach (bool b in Wait(0.5f)) { yield return b; }

            // ---- moving ----
            BattleSoldier before = Me(me.Key), after = before;
            string tried = string.Empty;
            bool early = false;
            foreach (Address d in BattleOrders.Around)
            {
                before = Me(me.Key);
                Address to = Tile(before, d, 2);
                if (!to.isValid) { continue; }
                BattleRequestsMark();
                Path(to, KeyCode.Mouse0);
                yield return true;
                early |= Asked();
                Path(to, KeyCode.Mouse0);
                yield return true;
                if (!Asked()) { tried += "no order "; continue; }
                foreach (bool b in Answer()) { yield return b; }
                after = Me(me.Key);
                tried += Code() + " ";
                if (Code() == BattleCode.Done) { break; }
            }
            Check("two clicks on a tile walk there", Code() == BattleCode.Done && (after.I != before.I || after.J != before.J) && after.Time < before.Time, tried + Show(before) + " -> " + Show(after));
            Check("the first click only shows the way", !early, early ? "it already asked" : "no order after one click");
            foreach (bool b in Agree(me.Key, "after the walk")) { yield return b; }

            // ---- turning ----
            tried = string.Empty;
            for (int n = 2; n < 7; n++)
            {
                before = Me(me.Key);
                Address to = Tile(before, BattleOrders.Around[((before.Facing == 255 ? 0 : before.Facing) + n) % 8], 1);
                if (!to.isValid) { continue; }
                BattleRequestsMark();
                Path(to, KeyCode.Mouse1);
                yield return true;
                if (!Asked()) { tried += "no order "; continue; }
                foreach (bool b in Answer()) { yield return b; }
                after = Me(me.Key);
                tried += Code() + " ";
                if (Code() == BattleCode.Done) { break; }
            }
            Check("a right click turns the soldier", Code() == BattleCode.Done && after.Facing != before.Facing, tried + Show(before) + " -> " + Show(after));
            foreach (bool b in Agree(me.Key, "after the turn")) { yield return b; }

            // ---- shooting: the way a player does it who holds the key for free fire ----
            tried = string.Empty;
            bool hit = false;
            BattleItem gun = Me(me.Key).Items.FirstOrDefault(i => i.Ammo > 0 && i.Modes.Length > 0);
            for (int n = 0; n < 8 && gun.Key != 0 && !hit; n++)
            {
                before = Me(me.Key);
                Address to = Tile(before, BattleOrders.Around[((before.Facing == 255 ? 0 : before.Facing) + n) % 8], 3);
                if (!to.isValid) { continue; }
                BattleRequestsMark();
                Do("fire mode", () => W.HandleEvent(new StartOrUpdateForcedFireModeCommand(BattleClicks.Local(W, gun.Id), gun.Modes[Array.IndexOf(gun.Costs, gun.Costs.Min())])));
                foreach (bool b in Wait(0.3f)) { yield return b; }
                Hover(to);
                foreach (bool b in Wait(0.7f)) { yield return b; }
                Hover(to);
                Pick(GCPickingReport.Context.Move, null, to, false);
                yield return true;
                if (!Asked()) { tried += "no order (" + Aim(body) + ") "; Do("stop aiming", () => W.HandleEvent(new StopForcedFireModeCommand())); continue; }
                foreach (bool b in Answer()) { yield return b; }
                after = Me(me.Key);
                tried += Code() + " ";
                hit = Code() == BattleCode.Done && after.Items.First(i => i.Key == gun.Key).Ammo < before.Items.First(i => i.Key == gun.Key).Ammo;
            }
            Check("picking a fire mode and clicking a tile shoots", hit && after.Time < before.Time, tried + Show(before) + " -> " + Show(after));
            foreach (bool b in Agree(me.Key, "after the shot")) { yield return b; }

            // ---- an enemy, if the start of this battle shows one that can be hit from here ----
            tried = string.Empty;
            foreach (BattleTarget t in S.Targets.ToArray())
            {
                Entity enemy = BattleClicks.Local(W, t.Id);
                if (enemy == null || !enemy.HasAddress()) { tried += "not on the guest "; continue; }
                before = Me(me.Key);
                BattleRequestsMark();
                Hover(enemy.Address().value, enemy);
                foreach (bool b in Wait(0.7f)) { yield return b; }
                Hover(enemy.Address().value, enemy);
                Pick(GCPickingReport.Context.Target, enemy, enemy.Address().value, false);
                yield return true;
                if (!Asked()) { tried += "no order (" + Aim(body) + ") "; continue; }
                foreach (bool b in Answer()) { yield return b; }
                after = Me(me.Key);
                Check("a click on an enemy shoots at it", Code() == BattleCode.Done && after.Time < before.Time, Code() + ": " + Show(before) + " -> " + Show(after));
                tried = null;
                break;
            }
            if (tried != null) { Log.Info("bprobe: NOT TESTED a click on an enemy (" + S.Targets.Length + " in sight: " + tried + ")"); }

            // ---- crouching, with the real button ----
            before = Me(me.Key);
            BattleRequestsMark();
            string pressed = Press(p => p is CrouchActParameters);
            yield return true;
            if (Asked()) { foreach (bool b in Answer()) { yield return b; } }
            after = Me(me.Key);
            Check("the crouch button crouches", Code() == BattleCode.Done && after.Crouched != before.Crouched, pressed + ", " + Code() + ": " + Show(before) + " -> " + Show(after));
            foreach (bool b in Agree(me.Key, "after crouching")) { yield return b; }

            // ---- things that must be refused ----
            if (his.Key != 0)
            {
                BattleSoldier was = Me(his.Key);
                BattleRequestsMark();
                Do("order to the host's soldier", () => W.HandleEvent(new CrouchActParameters(Body(his.Key), !was.Crouched).CreateActCommand(true, false)));
                foreach (bool b in Wait(1.5f)) { yield return b; }
                Check("refused: an order to the host's soldier", !Asked() && Me(his.Key).Crouched == was.Crouched && CrouchAct.IsCrouching(Body(his.Key)) == was.Crouched, "told: " + BattleClicks.Line);
            }
            Do("open the pack", () => W.HandleEvent(new DisplayInventoryOperationRequest(new Optional<Entity>(body))));
            foreach (bool b in Wait(0.5f)) { yield return b; }
            Check("refused: opening a pack", Ui() == "PlayerControl", "screen " + Ui() + ", told: " + BattleClicks.Line);
            Do("abort button", () => AccessTools.Method(typeof(GCTurnControlFragment), "OnAbortClicked").Invoke(Part<GCTurnControlFragment>(), null));
            foreach (bool b in Wait(0.7f)) { yield return b; }
            string dialog = Ui();
            var abort = UnityEngine.Object.FindObjectsOfType<AbortMissionElement>().FirstOrDefault();
            if (abort != null) { Do("abort for real", () => AccessTools.Method(typeof(AbortMissionElement), "OnAbortMissionClick").Invoke(abort, null)); }
            foreach (bool b in Wait(2f)) { yield return b; }
            Check("refused: aborting the mission", abort != null && dialog == "AbortMission" && Ui() == "PlayerControl" && S != null && S.PlayersTurn,
                "screen " + dialog + " -> " + Ui() + ", told: " + BattleClicks.Line);

            // ---- the end of the turn, with the real button's own handler ----
            int round = S.Round;
            Do("end turn button", () => AccessTools.Method(typeof(GCTurnControlFragment), "HandleEndTurn").Invoke(Part<GCTurnControlFragment>(), new object[] { true }));
            float asked = Time.realtimeSinceStartup;
            while (S != null && !S.GuestReady && S.Round == round && Time.realtimeSinceStartup - asked < 8f) { yield return true; }
            Check("End turn tells the host the guest is ready", S != null && (S.GuestReady || S.Round > round), "line: " + BattleClicks.Line);
            while (S != null && !(S.Round > round && S.PlayersTurn) && Time.realtimeSinceStartup - asked < 240f) { yield return true; }
            Check("the next round reaches the guest", S != null && S.Round > round && S.PlayersTurn, "round " + round + " -> " + (S == null ? -1 : S.Round) + " after " + (int)(Time.realtimeSinceStartup - asked) + "s");
            foreach (bool b in Wait(3f)) { yield return b; }
            if (S == null || !S.PlayersTurn || !Mine(Selected()))
            {
                Check("a soldier can be ordered in the next round", false, "selected " + Name(Selected()) + " ui=" + Ui());
                yield break;
            }
            me = S.Soldiers.First(s => s.Id == Replication.StateApplier.Map.HostIdLive(Selected().ID));
            BattleRequestsMark();
            pressed = Press(p => p is CrouchActParameters);
            yield return true;
            if (Asked()) { foreach (bool b in Answer()) { yield return b; } }
            Check("a soldier can be ordered in the next round", Code() == BattleCode.Done && Me(me.Key).Crouched != me.Crouched, pressed + ", " + Code() + ": " + Show(me) + " -> " + Show(Me(me.Key)));
            foreach (bool b in Agree(me.Key, "in the next round")) { yield return b; }
            foreach (bool b in Weapons(me.Key)) { yield return b; }
        }

        /// <summary>Overwatch, the weapon in hand, and a shot whose time units were kept.</summary>
        private static IEnumerable<bool> Weapons(int key)
        {
            Entity body = Body(key);
            BattleItem gun = Me(key).Items.FirstOrDefault(i => i.Ammo > 0 && i.Modes.Length > 0);
            if (gun.Key == 0) { Check("the soldier has a loaded gun", false, "none"); yield break; }
            Entity held = BattleClicks.Local(W, gun.Id);

            // ---- overwatch, off and on again (or the other way round) ----
            for (int n = 0; n < 2; n++)
            {
                bool on = !held.OverwatchReaction().value;
                BattleRequestsMark();
                foreach (GCItemFragment f in UnityEngine.Object.FindObjectsOfType<GCItemFragment>())
                {
                    // A soldier with two weapons has a button for each: only the one of this gun counts.
                    if (!Asked() && ReferenceEquals(Traverse.Create(f).Property("World").GetValue(), W) && Shows(f, held)) { Do("overwatch button", () => f.OnOverwatchToggleChanged(on)); }
                }
                yield return true;
                bool asked = Asked();
                if (asked) { foreach (bool b in Answer()) { yield return b; } }
                foreach (bool b in Until(() => held.OverwatchReaction().value == on)) { yield return b; }
                Check("the overwatch button turns it " + (on ? "on" : "off"), Code() == BattleCode.Done && held.OverwatchReaction().value == on,
                    (asked ? "asked, " : "no order, ") + Code() + ", the guest's copy shows " + held.OverwatchReaction().value);
            }

            // ---- a kept shot: only the time units kept for it are left ----
            int cost = gun.Costs.Min();
            string mode = gun.Modes[Array.IndexOf(gun.Costs, cost)], tried = string.Empty;
            for (int n = 0; n < 6 && Me(key).Time >= 2 * cost; n++) { foreach (bool b in Shoot(key, gun.Key, mode)) { yield return b; } tried += Code() + " "; }
            Func<object, bool> fire = p => p is ConflictResolutionCommand && Equals(((ConflictResolutionCommand)p).Conflict.AbilitySource, held)
                && ((ConflictResolutionCommand)p).Conflict.AbilityKey == mode;
            BattleSoldier before = Me(key);
            for (int n = 0; n < 2; n++)
            {
                bool keep = n == 0;
                BattleRequestsMark();
                string pressed = Press(fire, true);
                yield return true;
                if (Asked()) { foreach (bool b in Answer()) { yield return b; } }
                foreach (bool b in Until(() => body.HasReservedAction() == keep)) { yield return b; }
                Check(keep ? "a right click keeps time units for a shot" : "a second right click lets them go", Code() == BattleCode.Done && body.HasReservedAction() == keep,
                    pressed + ", " + Code() + ", shots before: " + tried + Show(Me(key)) + " cost=" + cost);
                foreach (bool b in Shoot(key, gun.Key, mode)) { yield return b; }
                // The game's own rule (FirearmAbility): kept time units do not count for any shot, not even this one.
                if (keep) { Check("a shot that needs the kept time units waits, as in the game", Code() == BattleCode.None && Me(key).Time == before.Time && before.Time < 2 * cost, Code() + ": " + Show(Me(key))); }
                else { Check("then the shot can be fired", Code() == BattleCode.Done && Me(key).Time < before.Time, Code() + ": " + Show(before) + " -> " + Show(Me(key))); }
            }
            foreach (bool b in Agree(key, "after the kept shot")) { yield return b; }

            // ---- the other weapon in hand ----
            BattleSoldier two = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && Body(s.Key).WeaponsInHands().Count() > 1);
            if (two.Key == 0) { Log.Info("bprobe: NOT TESTED the other weapon in hand (nobody holds two)"); }
            else
            {
                Entity he = Body(two.Key);
                Player().LinkToSelectedCombatant(he);
                foreach (bool b in Wait(0.5f)) { yield return b; }
                Entity other = he.WeaponsInHands().First(i => !he.HasActiveItem() || !Equals(i, he.ActiveItem().Value));
                BattleRequestsMark();
                if (other.GCItemMeta().CanBeActiveDualWielded()) { Do("other weapon", () => he.LinkToActiveItem(other)); }
                else { Do("other weapon", () => W.HandleEvent(new SwitchItemActParameters(he, other, null).CreateActCommand(true, false))); }
                yield return true;
                bool asked = Asked();
                if (asked) { foreach (bool b in Answer()) { yield return b; } }
                foreach (bool b in Until(() => he.HasActiveItem() && Equals(he.ActiveItem().Value, other))) { yield return b; }
                Check("a click takes the other weapon in hand", Code() == BattleCode.Done && he.HasActiveItem() && Equals(he.ActiveItem().Value, other), (asked ? "asked, " : "no order, ") + Code());
                Player().LinkToSelectedCombatant(body);
                foreach (bool b in Wait(0.5f)) { yield return b; }
            }
        }

        /// <summary>One shot at the ground, tried in every direction until the host takes one.</summary>
        private static IEnumerable<bool> Shoot(int key, int gunKey, string mode)
        {
            for (int n = 0; n < 8; n++)
            {
                BattleSoldier me = Me(key);
                BattleItem gun = me.Items.First(i => i.Key == gunKey);
                Address to = Tile(me, BattleOrders.Around[((me.Facing == 255 ? 0 : me.Facing) + n) % 8], 3);
                if (!to.isValid) { continue; }
                BattleRequestsMark();
                Do("fire mode", () => W.HandleEvent(new StartOrUpdateForcedFireModeCommand(BattleClicks.Local(W, gun.Id), mode)));
                foreach (bool b in Wait(0.3f)) { yield return b; }
                Hover(to);
                foreach (bool b in Wait(0.7f)) { yield return b; }
                Hover(to);
                Pick(GCPickingReport.Context.Move, null, to, false);
                yield return true;
                if (!Asked()) { Do("stop aiming", () => W.HandleEvent(new StopForcedFireModeCommand())); continue; }
                foreach (bool b in Answer()) { yield return b; }
                if (Code() == BattleCode.Done || Code() == BattleCode.NotEnoughTime) { yield break; }
            }
        }

        private static bool Shows(GCItemFragment f, Entity item)
        {
            Entity slot = f.ItemSlot.IsSet ? f.ItemSlot.Value : null;
            return slot != null && W.GetSystem<Xenonauts.Common.Systems.InventorySystem>().GetItemsOrPreviewedItemRequestsFromSlot(slot).Any(i => Equals(i, item));
        }

        private static IEnumerable<bool> Until(Func<bool> seen)
        {
            float from = Time.realtimeSinceStartup;
            while (!seen() && Time.realtimeSinceStartup - from < 6f) { yield return true; }
        }

        /// <summary>The host ends the turn when the guest is ready, and stays for the guest's last order.</summary>
        internal static IEnumerable<bool> RunHost()
        {
            World w = BattleOrders.BattleWorld();
            int round = BattleOrders.Round(w);
            float from = Time.realtimeSinceStartup;
            while (BattleOrders.View == null || !BattleOrders.View.GuestReady)
            {
                if (Time.realtimeSinceStartup - from > 240f) { Check("the guest got ready", false, "waited 240 s"); yield break; }
                yield return true;
            }
            string wrong = string.Empty;
            int mineSeen = 0;
            Entity me = BattleOrders.Player(w);
            for (int n = 0; n < 14; n++)
            {
                Optional<Entity> to = CombatantTurnStatusSystem.CycleToNextUnfinishedTurnCombatant(me, me.HasSelectedCombatant() ? me.SelectedCombatant().Value : null, 0, 0);
                if (!to.IsSet) { break; }
                if (BattleOrders.GuestCommands(to.Value)) { wrong += Name(to.Value) + " "; } else { mineSeen++; }
            }
            Check("the host's Tab and End Turn stay with the host's soldiers", wrong.Length == 0 && mineSeen > 0, mineSeen + " steps to own soldiers, to the guest's: " + (wrong.Length == 0 ? "none" : wrong));
            bool ended = w.GetSystem<GroundCombatUIStateSystem>().TryEndTurn(w, BattleOrders.Player(w));
            Check("the host's click ends the turn the guest is ready for", ended, "round " + round);
            from = Time.realtimeSinceStartup;
            while ((BattleOrders.Round(w) == round || !BattleOrders.PlayersTurn(w)) && Time.realtimeSinceStartup - from < 240f) { yield return true; }
            Check("the battle goes on after the guest tried to abort it", BattleOrders.PlayersTurn(w), "round " + BattleOrders.Round(w));
            foreach (bool b in Wait(75f)) { yield return b; }
        }

        // ---- hands ----

        /// <summary>One click that throws must not cost the rest of the run: it is logged and its check fails.</summary>
        private static void Do(string what, Action hand)
        {
            try { hand(); }
            catch (Exception ex) { Log.Exception("bprobe hand: " + what, ex); }
        }

        private static T Part<T>() where T : UnityEngine.Object
        {
            T part = UnityEngine.Object.FindObjectsOfType<T>().FirstOrDefault(x => ReferenceEquals(Traverse.Create(x).Property("World").GetValue(), W));
            if (part == null) { throw new Exception(typeof(T).Name + " is not on the screen"); }
            return part;
        }

        /// <summary>Why a click may have been ignored: 0 nothing chosen, 1 aiming at an enemy, 2 free fire.</summary>
        private static string Aim(Entity body)
        {
            string aim = "?";
            Do("aim", () => aim = "aim=" + (int)Traverse.Create(Part<SelectionFrameFragment>()).Property("State").GetValue() + " idle=" + Xenonauts.GroundCombat.Utils.GroundCombatEntityExtensions.IsAnimationIdle(body));
            return aim;
        }

        private static readonly Vector2 Middle = new Vector2(Screen.width / 2f, Screen.height / 2f);

        /// <summary>What the game's picking would have said had the mouse been over this.</summary>
        private static T Over<T>(T report, GCPickingReport.Context context, Entity what, Address at) where T : InputReport
        {
            var pick = new GCPickingReport();
            Traverse t = Traverse.Create(pick);
            t.Property("World").SetValue(W);
            t.Property("InputReport").SetValue(report);
            t.Property("Board").SetValue(W.GetSystem<BoardSystem>().Board);
            var ground = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(RaycastResult));
            foreach (var part in new Dictionary<string, object> { { "success", true }, { "point", at.position }, { "target", what }, { "address", at } })
            {
                AccessTools.Field(typeof(RaycastResult), part.Key).SetValue(ground, part.Value);
            }
            t.Property("BoardResult").SetValue(ground);
            t.Property("CurrentContext").SetValue(context);
            t.Property("PickedAddress").SetValue(at);
            t.Property("PickedEntity").SetValue(what);
            t.Property("Success").SetValue(true);
            t.Property("Entities").SetValue(what == null ? new List<Entity>() : new List<Entity> { what });
            report.Context.Clear();
            report.Context.Add(pick);
            return report;
        }

        private static MouseCodeStateReport Button(KeyCode key) { return new MouseCodeStateReport(Middle, KeyState.Down, key, Modifiers.None); }

        private static void Pick(GCPickingReport.Context context, Entity what, Address at, bool right)
        {
            Do("click", () => Part<SelectionFrameFragment>().OnInput(Over(Button(right ? KeyCode.Mouse1 : KeyCode.Mouse0), context, what, at)));
        }

        private static void Path(Address to, KeyCode key)
        {
            Do("click on the ground", () => Part<MovementControlFragment>().HandlePathClick(Over(Button(key), GCPickingReport.Context.Move, null, to)));
        }

        private static void Hover(Address at, Entity enemy = null)
        {
            Do("mouse over", () => Part<SelectionFrameFragment>().ProcessMouseHoverReport(
                Over(new MouseHoverReport(Middle, KeyState.None, KeyCode.None, Modifiers.None),
                    enemy == null ? GCPickingReport.Context.Move : GCPickingReport.Context.Target, enemy, at)));
        }

        private static string Press(Func<object, bool> which, bool right = false)
        {
            foreach (GCOperationButtonController b in UnityEngine.Object.FindObjectsOfType<GCOperationButtonController>())
            {
                if (b.Target == null || !which(b.Target.Parameters)) { continue; }
                Do("button", () => AccessTools.Method(typeof(GCOperationButtonController), right ? "OnRightButtonClicked" : "OnLeftButtonClicked").Invoke(b, new object[] { null }));
                return "button pressed";
            }
            return "no such button on screen";
        }

        /// <summary>A click on the picture of what is in a hand: that is how a detonator is set off, its own buttons are hidden.</summary>
        private static string PressItem(Entity item)
        {
            foreach (GCItemFragment f in UnityEngine.Object.FindObjectsOfType<GCItemFragment>())
            {
                var slot = (Artitas.Utils.Optional<Entity>)Traverse.Create(f).Property("ItemSlot").GetValue();
                if (item == null || !slot.IsSet || !slot.Value.HasInventory() || !slot.Value.Inventory().Contains(item)) { continue; }
                Do("item", () => AccessTools.Method(typeof(GCItemFragment), "ButtonItemClicked").Invoke(f, new object[] { null }));
                return "item pressed";
            }
            return "no such item on screen";
        }

        /// <summary>A click on "leave the battle" on the portrait of the soldier in hand, if the game shows it.</summary>
        private static string PressLeave(Entity soldier)
        {
            string said = "no portrait of him";
            foreach (GCControlledActorController c in UnityEngine.Object.FindObjectsOfType<GCControlledActorController>())
            {
                if (soldier == null || !Equals(Traverse.Create(c).Property("Target").GetValue(), soldier)) { continue; }
                if (c.Extract == null || !c.Extract.gameObject.activeInHierarchy) { said = "leave button hidden"; continue; }
                Do("leave button", () => c.Extract.onLeftClick.Invoke(new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current)));
                return "leave pressed";
            }
            return said;
        }

        // ---- eyes ----

        private static BattleResultMsg _mark;
        private static bool _marked;

        private static void BattleRequestsMark() { _mark = BattleRequests.LastResult; _marked = true; }

        /// <summary>An order went out since the mark, answered or not.</summary>
        private static bool Asked() { return BattleRequests.Waiting || BattleClicks.Queued > 0 || !ReferenceEquals(_mark, BattleRequests.LastResult); }

        private static BattleCode Code()
        {
            BattleResultMsg r = BattleRequests.LastResult;
            return r == null || (_marked && ReferenceEquals(r, _mark)) ? BattleCode.None : r.Code;
        }

        private static IEnumerable<bool> Answer()
        {
            float from = Time.realtimeSinceStartup;
            while ((BattleRequests.Waiting || BattleClicks.Queued > 0) && Time.realtimeSinceStartup - from < 100f) { yield return true; }
            foreach (bool b in Wait(1.2f)) { yield return b; } // the list follows the answer
        }

        private static IEnumerable<bool> Wait(float seconds)
        {
            float to = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < to) { yield return true; }
        }

        /// <summary>The guest's own copy shows the soldier as the host's list has it.</summary>
        private static IEnumerable<bool> Agree(int key, string when)
        {
            float from = Time.realtimeSinceStartup;
            string host = null, guest = null;
            while (Time.realtimeSinceStartup - from < 10f)
            {
                BattleSoldier s = Me(key);
                Entity e = Body(key);
                BattleItem gun = s.Items.FirstOrDefault(i => i.Ammo >= 0);
                host = Show(s) + " ammo=" + (gun.Key == 0 ? -1 : gun.Ammo);
                Address at = e.Address().value;
                guest = Show(new BattleSoldier
                {
                    Floor = at.floor, I = at.i, J = at.j, Facing = BattleOrders.Facing(e), Time = (int)e.TimeUnits().Value,
                    Health = (int)e.HitPoints().Value, Crouched = CrouchAct.IsCrouching(e),
                }) + " ammo=" + (gun.Key == 0 ? -1 : BattleOrders.Ammo(e, BattleClicks.Local(W, gun.Id)));
                if (host == guest) { break; }
                yield return true;
            }
            Check("both PCs show the same " + when, host == guest, "host " + host + ", guest " + guest);
        }

        private static void Check(string what, bool ok, string saw) { BattleProbe.Check(what, ok, saw); }

        private static string Ui()
        {
            try { return BattleMirror.Watching ? W.GetSystem<GroundCombatUIStateSystem>().StateAccessor().ToString() : "-"; }
            catch { return "?"; }
        }

        private static Entity Player() { return BattleOrders.Player(W); }

        private static Entity Selected()
        {
            Entity p = Player();
            return p != null && p.HasSelectedCombatant() ? p.SelectedCombatant().Value : null;
        }

        private static bool Mine(Entity e)
        {
            return e != null && S != null && S.Soldiers.Any(s => s.Yours && s.Id == Replication.StateApplier.Map.HostIdLive(e.ID));
        }

        private static BattleSoldier Me(int key) { return S == null ? default(BattleSoldier) : S.Soldiers.FirstOrDefault(s => s.Key == key); }

        private static Entity Body(int key) { return BattleClicks.Local(W, Me(key).Id); }

        private static Address Tile(BattleSoldier s, Address way, int steps)
        {
            BoardParam p = W.GetSystem<BoardSystem>().Board.BoardParam;
            int i = s.I + way.i * steps * 2, j = s.J + way.j * steps * 2;
            return Address.ComputeValidity(s.Floor, i, j, p) ? new Address(s.Floor, i, j, p) : Address.EMPTY;
        }

        private static string Name(Entity e) { return e == null ? "nobody" : e.HasName() ? e.Name().value : "unit " + e.ID; }

        private static string Show(BattleSoldier s)
        {
            return "at=" + s.Floor + "," + s.I + "," + s.J + " facing=" + s.Facing + " tu=" + s.Time + " hp=" + s.Health + (s.Crouched ? " crouched" : string.Empty);
        }
    }
}
#endif
