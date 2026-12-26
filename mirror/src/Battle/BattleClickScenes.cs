#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using Common.Content;
using Common.Boards.System;
using Common.Components;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using Common.Input.DataStructures;
using Common.Input;
using Common.Picking;
using Common.Screens.DataStructures;
using GroundCombat.Systems;
using X2Coop.Session;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.UI.Systems;
using Xenonauts.GroundCombat.UI;
using Xenonauts.UI;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Picking;
using Xenonauts.GroundCombat.UI.Fragments;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.Common.Components.Item;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only (-x2coop.battleClicks=2). Three scenes the host sets up in a ready-made battle and the
    /// guest plays by clicking: healing an unconscious friend, planting and setting off a charge with friends
    /// near, and a soldier who dies while walking for the guest.
    /// </summary>
    internal static partial class BattleClickScript
    {
        internal static bool Scenes { get { return DebugSettings.GetInt("battleClicks", 0) >= 2; } }
        private static bool Grenades { get { return DebugSettings.GetInt("battleClicks", 0) == 3; } } // BattleGrenadeScene.cs

        // ---- host ----

        internal static IEnumerable<bool> RunHostScenes()
        {
            if (Grenades) { foreach (bool b in RunHostGrenades()) { yield return b; } yield break; }
            if (Fixes) { foreach (bool b in RunHostFixes()) { yield return b; } yield break; } // BattleFixScenes.cs
            World w = BattleOrders.BattleWorld();
            List<Entity> men = BattleOrders.Player(w).Controlling().Where(e => e.IsCombatantConsciousOnBoard() && e.GCCombatantMeta().CanBeHealed()).ToList();
            List<Entity> his = men.Where(BattleOrders.GuestCommands).ToList();
            Entity medic = his.FirstOrDefault(e => Held(e, typeof(MedikitConflict)) != null);
            if (medic == null) { medic = his[0]; Hand(w, medic, "item/weapon/medikit"); }
            Entity bearer = his.First(e => !Equals(e, medic));
            // Enough to live through the blast. The patient stays as he is: stunned means more stun than hit points.
            Hand(w, bearer, "item/weapon/c4_charge");
            Entity patient = men.Where(e => !Equals(e, medic) && !Equals(e, bearer)).OrderBy(e => (e.Address().value.position - medic.Address().value.position).sqrMagnitude).First();
            foreach (Entity e in men.Where(m => !Equals(m, patient))) { e.AddHitPoints(0f, 400f, 400f); }
            patient.AddHitPoints(0f, 20f, 50f);
            patient.AddStun(0f, 45f, 50f);
            foreach (bool b in Until(() => !patient.IsCombatantConscious())) { yield return b; }
            Check("scene: a medic, a charge and an unconscious soldier", Held(medic, typeof(MedikitConflict)) != null && Held(bearer, typeof(PlantExplosiveConflict)) != null
                && patient.LifeStatus().IsUnconscious(), "medic " + medic.ID + ", bearer " + bearer.ID + ", patient " + patient.ID + " hp=" + patient.HitPoints().Value + "/" + patient.HitPoints().Maximum + " stun=" + patient.Stun().Value + "/" + patient.Stun().Maximum
                + ", medic holds " + string.Join(", ", BattleOrders.Items(medic).Select(i => i.Name()?.value)));

            // The charge is planted and gone again: the next of the guest's soldiers to walk is the one that dies.
            float from = Time.realtimeSinceStartup;
            while (Held(bearer, typeof(DetonateConflict)) == null && Time.realtimeSinceStartup - from < 150f) { yield return true; }
            float planted = Time.realtimeSinceStartup;
            while (Held(bearer, typeof(DetonateConflict)) != null && Time.realtimeSinceStartup - planted < 10f) { yield return true; }
            Dictionary<Entity, Vector3> stood = his.Where(e => e.IsAlive() && e.HasAddress()).ToDictionary(e => e, e => e.Address().value.position);
            Entity victim = null;
            while (victim == null && Time.realtimeSinceStartup - from < 260f)
            {
                victim = his.FirstOrDefault(e => !Equals(e, bearer) && !Equals(e, medic) && e.IsCombatantConsciousOnBoard() && !e.IsAnimationIdle()
                    && stood.ContainsKey(e) && e.Address().value.position != stood[e]);
                yield return true;
            }
            if (victim != null)
            {
                victim.HitPointsToMinimum();
            }
            Check("scene: a soldier dies while walking for the guest", victim != null, victim == null ? "nobody walked" : "soldier " + victim.ID);
            // As the game does when a soldier stops inside the exit zone; this map has none.
            foreach (Entity e in his.Where(e => e.IsCombatantConsciousOnBoard())) { e.AddGCCombatantMeta(e.GCCombatantMeta().value | MayLeave); e.DeltaTimeUnits(100f); }
            from = Time.realtimeSinceStartup;
            while (!(BattleOrders.View != null && BattleOrders.View.GuestReady) && Time.realtimeSinceStartup - from < 90f)
            {
                // Two loads in a row cost more than a soldier's whole turn.
                foreach (Entity e in his.Where(e => e.IsCombatantConsciousOnBoard() && e.IsAnimationIdle() && e.TimeUnits().Value < 35f)) { e.DeltaTimeUnits(100f); }
                yield return true;
            }
            List<Entity> gone = his.Where(e => e.IsAlive() && !e.IsMemberOfOnBoard()).ToList();
            Check("scene: one soldier left the battle alive", gone.Count == 1 && !Equals(gone[0], victim), string.Join(", ", gone.Select(e => "soldier " + e.ID)));
            Check("the guest got ready after the loss", BattleOrders.View != null && BattleOrders.View.GuestReady, "dead=" + (victim != null && !victim.IsAlive()));
            foreach (bool b in Wait(8f)) { yield return b; }
        }

        /// <summary>A new item in a soldier's second slot, linked as the game links a detonator.</summary>
        private static void Hand(World w, Entity soldier, string what)
        {
            Do("give " + what, () =>
            {
                AssetDescriptor d = AssetDescriptor.Construct<Template>(what, GameScreens.GroundCombat);
                AssetReference.ContentManager.Load(d);
                Entity item = AssetReference.ContentManager.Get(d).Get<Template>().Create(w);
                Entity slot = soldier.GetSlot(CombatantSlots.Secondary()).Value;
                foreach (Entity old in soldier.InventorySlots().GetInventoryOfSlot(CombatantSlots.Secondary()).ToList()) { old.Delete(); }
                item.LinkToCarrier(slot);
            });
        }

        // ---- guest ----

        private static IEnumerable<bool> RunGuestScenes()
        {
            if (Grenades) { foreach (bool b in RunGuestGrenades()) { yield return b; } yield break; }
            // The host makes these two out of nothing; in a real mission both PCs load them with the soldiers' gear.
            foreach (string what in new[] { "item/weapon/medikit", "item/weapon/c4_charge" }) { Do("load " + what, () => AssetReference.ContentManager.Load(AssetDescriptor.Construct<Template>(what, GameScreens.GroundCombat))); }
            float from = Time.realtimeSinceStartup;
            Func<BattleSoldier> hurt = () => S.Soldiers.FirstOrDefault(s => Body(s.Key) != null && Body(s.Key).LifeStatus().IsUnconscious());
            while (Time.realtimeSinceStartup - from < 40f && (hurt().Key == 0 || Holder(typeof(PlantExplosiveConflict)).Key == 0 || Holder(typeof(MedikitConflict)).Key == 0)) { yield return true; }
            BattleSoldier patient = hurt(), medic = Holder(typeof(MedikitConflict)), bearer = Holder(typeof(PlantExplosiveConflict));
            Check("the guest sees the medic, the charge and the unconscious soldier", patient.Key != 0 && medic.Key != 0 && bearer.Key != 0,
                "medic " + medic.Key + ", bearer " + bearer.Key + ", patient " + Show(patient));

            if (patient.Key != 0 && medic.Key != 0) { foreach (bool b in Heal(medic.Key, patient.Key)) { yield return b; } }
            if (medic.Key != 0 && DebugSettings.GetInt("battleNight", 0) == 1) { foreach (bool b in Flare(medic.Key)) { yield return b; } }
            if (bearer.Key != 0) { foreach (bool b in Halt(bearer.Key)) { yield return b; } }
            if (bearer.Key != 0) { foreach (bool b in Blast(bearer.Key)) { yield return b; } }

            // ---- a soldier who dies while walking ----
            BattleSoldier lost = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Key != medic.Key && s.Key != bearer.Key && s.Time > 20);
            if (lost.Key == 0) { Check("a soldier is left to lose", false, "none"); yield break; }
            foreach (bool b in Take(lost.Key)) { yield return b; }
            foreach (int far in new[] { 4, 3, 2 })
            {
                foreach (Address d in BattleOrders.Around)
                {
                    if (Asked()) { break; }
                    foreach (bool b in Walk(Tile(lost, d, far))) { yield return b; }
                }
            }
            bool asked = Asked();
            foreach (bool b in Answer()) { yield return b; }
            foreach (bool b in Until(() => !Me(lost.Key).Able)) { yield return b; }
            Check("an order whose soldier dies is answered", asked && !BattleRequests.Waiting && (Code() == BattleCode.Stopped || Code() == BattleCode.Unknown), (asked ? "asked, " : "no order, ") + Code() + ", told: " + BattleClicks.Line);
            Entity body = Body(lost.Key);
            Check("the guest sees him dead", !Me(lost.Key).Able && Me(lost.Key).Health <= 0 && (body == null || !body.IsCombatantConscious()), "able=" + Me(lost.Key).Able + " " + Show(Me(lost.Key)));
            BattleSoldier other = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Key != lost.Key && s.Time > 12);
            foreach (bool b in Take(other.Key)) { yield return b; }
            BattleRequestsMark();
            string pressed = Press(p => p is CrouchActParameters);
            yield return true;
            if (Asked()) { foreach (bool b in Answer()) { yield return b; } }
            Check("the next soldier takes orders after the loss", Code() == BattleCode.Done && Me(other.Key).Crouched != other.Crouched, pressed + ", " + Code() + ": " + Show(Me(other.Key)));
            foreach (bool b in Pack(other.Key)) { yield return b; }
            foreach (bool b in Leave(other.Key)) { yield return b; }
            Do("end turn button", () => AccessTools.Method(typeof(GCTurnControlFragment), "HandleEndTurn").Invoke(Part<GCTurnControlFragment>(), new object[] { true }));
            foreach (bool b in Until(() => S != null && S.GuestReady)) { yield return b; }
            Check("End turn still works after the loss", S != null && S.GuestReady, "line: " + BattleClicks.Line);
        }

        private static IEnumerable<bool> Heal(int medic, int patient)
        {
            foreach (bool b in Take(medic)) { yield return b; }
            Entity kit = Held(Body(medic), typeof(MedikitConflict));
            BattleSoldier before = Me(medic), hurt = Me(patient);
            string tried = string.Empty;
            // From where he stands first (the game may walk him there itself), then from the tiles around the patient.
            for (int n = -1; n < 8 && Code() != BattleCode.Done; n++)
            {
                if (n >= 0)
                {
                    BattleRequestsMark();
                    foreach (bool b in Walk(Tile(Me(patient), BattleOrders.Around[n], 1))) { yield return b; }
                    if (!Asked()) { tried += "no way "; continue; }
                    foreach (bool b in Answer()) { yield return b; }
                    tried += "walk " + Code() + " ";
                    if (Code() != BattleCode.Done) { continue; }
                }
                BattleRequestsMark();
                foreach (bool b in Use(Body(medic), kit, Body(patient).Address().value, Body(patient))) { yield return b; }
                tried += "heal " + (Asked() ? "" : "no order (" + Aim(Body(medic)) + ") ");
                if (!Asked()) { continue; }
                foreach (bool b in Answer()) { yield return b; }
                tried += Code() + " ";
                if (n >= 0) { break; }
            }
            foreach (bool b in Until(() => Me(patient).Health > hurt.Health)) { yield return b; }
            Check("a click heals the unconscious soldier", Code() == BattleCode.Done && Me(patient).Health > hurt.Health, tried + "patient hp " + hurt.Health + " -> " + Me(patient).Health + ", medic " + Show(before) + " -> " + Show(Me(medic)));
            foreach (bool b in Agree(medic, "after healing")) { yield return b; }
            foreach (bool b in Agree(patient, "of the patient")) { yield return b; }
        }

        /// <summary>Night only: the flare's own button, then a click on a tile.</summary>
        private static IEnumerable<bool> Flare(int who)
        {
            foreach (bool b in Take(who)) { yield return b; }
            Entity flare = W.FindTagged(GroundCombatConstants.NIGHT_MISSION_FLARE_TAG);
            BattleSoldier before = Me(who);
            string tried = "night=" + W.GetSystem<LightSystem>().Mode + " flare=" + (flare == null ? "none" : flare.ID.ToString()) + " ";
            for (int n = 0; n < 8 && flare != null && Code() != BattleCode.Done; n++)
            {
                Address to = Tile(Me(who), BattleOrders.Around[n], 4);
                if (!to.isValid) { continue; }
                BattleRequestsMark();
                tried += Press(p => p is ConflictTargetSelectionCommand && Equals(((ConflictTargetSelectionCommand)p).Conflict.AbilitySource, flare)) + " ";
                foreach (bool b in Wait(0.3f)) { yield return b; }
                Hover(to, null);
                foreach (bool b in Wait(0.7f)) { yield return b; }
                Hover(to, null);
                Pick(GCPickingReport.Context.Move, null, to, false);
                yield return true;
                if (!Asked())
                {
                    tried += "no order (" + Aim(Body(who)) + ") ";
                    Do("stop aiming", () => W.HandleEvent(new StopForcedFireModeCommand()));
                    continue;
                }
                foreach (bool b in Answer()) { yield return b; }
                tried += Code() + " ";
            }
            Check("a click throws a flare at night", Code() == BattleCode.Done && Me(who).Time < before.Time, tried + Show(before) + " -> " + Show(Me(who)));
            foreach (bool b in Agree(who, "after the flare")) { yield return b; }
        }

        private static void PackButton(int who)
        {
            Do("pack button", () => AccessTools.Method(typeof(GroundCombatUIStateSystem), "ShowInventoryUI")
                .Invoke(W.GetSystem<GroundCombatUIStateSystem>(), new object[] { new DisplayInventoryOperationRequest(Body(who)) }));
        }

        private static bool Lies(int item, string place) { return BattlePackView.In(place).Any(r => r.Id == item); }

        private static string Listed()
        {
            return string.Join("; ", BattlePlaces.All.Select(p => p + ": " + string.Join(", ", BattlePackView.In(p).Select(r => r.Text).ToArray())).ToArray());
        }

        /// <summary>The pack window: something is dropped, picked up again, and a weapon is unloaded.</summary>
        private static IEnumerable<bool> Pack(int who)
        {
            PackButton(who);
            yield return true;
            Check("the pack button opens the pack window", BattlePackView.IsOpen && BattlePlaces.OnSoldier.Any(p => BattlePackView.In(p).Count > 0), Listed());
            string from = new[] { BattlePlaces.Belt, BattlePlaces.Pack, BattlePlaces.Hand, BattlePlaces.Other }.FirstOrDefault(p => BattlePackView.In(p).Count > 0);
            if (from != null)
            {
                int item = BattlePackView.In(from)[0].Id;
                foreach (string to in new[] { BattlePlaces.Ground, from })
                {
                    float time = Me(who).Time;
                    BattleRequestsMark();
                    Do("move to " + to, () => BattlePackView.Press(item, to));
                    foreach (bool b in Answer()) { yield return b; }
                    foreach (bool b in Until(() => Lies(item, to))) { yield return b; }
                    Check(to == BattlePlaces.Ground ? "an item is dropped" : "it is picked up again", Code() == BattleCode.Done && Lies(item, to) && BattlePlaces.All.Count(p => Lies(item, p)) == 1,
                        Code() + ", item " + item + " " + from + ", time " + time + " -> " + Me(who).Time + ", " + Listed());
                    foreach (bool b in Agree(who, "after moving an item to " + to)) { yield return b; }
                }
            }
            string held = BattlePlaces.OnSoldier.FirstOrDefault(p => BattlePackView.In(p).Any(r => r.Choices.Any(c => c.Place == BattlePlaces.Unload)));
            if (held != null)
            {
                int gun = BattlePackView.In(held).First(r => r.Choices.Any(c => c.Place == BattlePlaces.Unload)).Id;
                BattleRequestsMark();
                Do("unload", () => BattlePackView.Press(gun, BattlePlaces.Unload));
                foreach (bool b in Answer()) { yield return b; }
                Func<bool> empty = () => BattlePackView.In(held).Any(r => r.Id == gun && r.Choices.All(c => c.Place != BattlePlaces.Unload));
                foreach (bool b in Until(empty)) { yield return b; }
                Check("a weapon is unloaded", Code() == BattleCode.Done && empty(), Code() + ", " + Listed());
                foreach (bool b in Agree(who, "after unloading")) { yield return b; }
                // Empty weapon first, then another kind of ammunition while one is in it.
                foreach (string what in new[] { "an empty weapon is loaded again", "it is loaded with other ammunition" })
                {
                    BattlePackView.Row magazine = BattlePackView.In(BattlePlaces.Belt).LastOrDefault(r => r.Choices.Any(c => c.Place == BattlePlaces.Load));
                    int time = Me(who).Time;
                    BattleRequestsMark();
                    Do("load", () => BattlePackView.Press(magazine.Id, BattlePlaces.Load));
                    foreach (bool b in Answer()) { yield return b; }
                    Func<bool> full = () => BattlePack.Magazine(W.EntityManager.GetEntity(gun))?.ID == magazine.Id;
                    foreach (bool b in Until(full)) { yield return b; }
                    Check(what, magazine.Id != 0 && Code() == BattleCode.Done && full(), Code() + ", " + magazine.Text + ", time " + time + " -> " + Me(who).Time + ", " + Listed());
                    foreach (bool b in Agree(who, "after loading")) { yield return b; }
                }
            }
            PackButton(who);
            yield return true;
            Check("the pack button closes it again", !BattlePackView.IsOpen, "open=" + BattlePackView.IsOpen);
        }

        /// <summary>A long walk, broken off by a double click on the ground.</summary>
        private static IEnumerable<bool> Halt(int who)
        {
            foreach (bool b in Take(who)) { yield return b; }
            BattleSoldier before = Me(who);
            Address to = default(Address);
            BattleRequestsMark();
            foreach (int far in new[] { 5, 4, 3 })
            {
                foreach (Address d in BattleOrders.Around)
                {
                    if (Asked()) { break; }
                    to = Tile(before, d, far);
                    foreach (bool b in Walk(to)) { yield return b; }
                }
            }
            bool asked = Asked();
            foreach (bool b in Wait(0.4f)) { yield return b; }
            bool walking = BattleRequests.Walking(who);
            Path(to, KeyCode.Mouse0);
            yield return true;
            Path(to, KeyCode.Mouse0);
            yield return true;
            string told = BattleClicks.Line;
            foreach (bool b in Answer()) { yield return b; }
            Check("a double click stops the walk", asked && walking && Code() == BattleCode.Stopped,
                "asked=" + asked + " walking=" + walking + " told: " + told + ", " + Code() + ": " + Show(before) + " -> " + Show(Me(who)));
            foreach (bool b in Agree(who, "after stopping")) { yield return b; }
        }

        private const GCCombatantMetaComponent.Type MayLeave = GCCombatantMetaComponent.Type.Extractable;

        /// <summary>The button on the portrait: the soldier walks out of the battle for good.</summary>
        private static IEnumerable<bool> Leave(int who)
        {
            foreach (bool b in Take(who)) { yield return b; }
            Entity body = Body(who);
            foreach (bool b in Until(() => body.GCCombatantMeta().Has(MayLeave))) { yield return b; }
            BattleRequestsMark();
            string pressed = PressLeave(body);
            yield return true;
            bool asked = Asked();
            if (asked) { foreach (bool b in Answer()) { yield return b; } }
            Check("a click on the portrait takes him out of the battle", asked && Code() == BattleCode.Done, pressed + ", " + (asked ? "asked, " : "no order, ") + Code() + ", told: " + BattleClicks.Line);
            foreach (bool b in Until(() => !body.IsMemberOfOnBoard() && !Me(who).Able)) { yield return b; }
            Check("the guest sees him gone, not dead", !body.IsMemberOfOnBoard() && !Me(who).Able && !body.LifeStatus().IsDead(), "on board=" + body.IsMemberOfOnBoard() + " " + Show(Me(who)));
            BattleSoldier next = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Key != who);
            foreach (bool b in Take(next.Key)) { yield return b; }
            Check("the others are still there to command", next.Key != 0 && Body(next.Key) != null && Body(next.Key).IsMemberOfOnBoard(), Show(next));
        }

        private static IEnumerable<bool> Blast(int bearer)
        {
            foreach (bool b in Take(bearer)) { yield return b; }
            string tried = string.Empty;
            BattleRequestsMark();
            for (int n = 0; n < 8 && Code() != BattleCode.Done; n++)
            {
                Address to = Tile(Me(bearer), BattleOrders.Around[n], 1);
                if (!to.isValid) { continue; }
                BattleRequestsMark();
                foreach (bool b in Use(Body(bearer), Held(Body(bearer), typeof(PlantExplosiveConflict)), to, null)) { yield return b; }
                if (!Asked()) { tried += "no order (" + Aim(Body(bearer)) + ") "; continue; }
                foreach (bool b in Answer()) { yield return b; }
                tried += Code() + " ";
            }
            foreach (bool b in Until(() => Held(Body(bearer), typeof(DetonateConflict)) != null)) { yield return b; }
            bool planted = Held(Body(bearer), typeof(DetonateConflict)) != null;
            Check("a click plants the charge and leaves the detonator", Code() == BattleCode.Done && planted, tried + Show(Me(bearer)));
            foreach (bool b in Agree(bearer, "after planting")) { yield return b; }
            if (!planted) { yield break; }
            foreach (bool b in Wait(1f)) { yield return b; }
            BattleSoldier before = Me(bearer);
            for (int n = 0; n < 2; n++)
            {
                BattleRequestsMark();
                string pressed = PressItem(Held(Body(bearer), typeof(DetonateConflict)));
                if (pressed != "item pressed") { pressed += " (" + Loaded(Body(bearer)) + ")"; }
                yield return true;
                bool asked = Asked();
                if (asked) { foreach (bool b in Answer()) { yield return b; } }
                if (n == 0)
                {
                    Check("the detonator warns first when friends are near", Code() == BattleCode.FriendsNear && Held(Body(bearer), typeof(DetonateConflict)) != null,
                        pressed + ", " + (asked ? "asked, " : "no order, ") + Code() + ", told: " + BattleClicks.Line);
                    continue;
                }
                foreach (bool b in Until(() => Held(Body(bearer), typeof(DetonateConflict)) == null)) { yield return b; }
                Check("the second click sets it off", Code() == BattleCode.Done && Held(Body(bearer), typeof(DetonateConflict)) == null, pressed + ", " + (asked ? "asked, " : "no order, ") + Code() + ": " + Show(before) + " -> " + Show(Me(bearer)));
            }
            foreach (bool b in Wait(2f)) { yield return b; }
            foreach (bool b in Agree(bearer, "after the blast")) { yield return b; }
        }

        /// <summary>What the detonator's button depends on.</summary>
        private static string Loaded(Entity soldier)
        {
            string said = "not looked";
            Do("look at the detonator", () =>
            {
                Entity item = Held(soldier, typeof(DetonateConflict));
                if (item == null) { said = "no detonator"; return; }
                List<Entity> inside = item.HasInventory() ? item.Inventory().ToList() : new List<Entity>();
                said = "active=" + (soldier.HasActiveItem() && Equals(soldier.ActiveItem().Value, item)) + " detonator=" + item.IsDetonator() + " carried=" + item.HasCarrier() + " inside=" + inside.Count
                    + (inside.Count > 0 ? " placed=" + inside[0].HasAddress() : "");
                if (inside.Count == 0) { return; }
                string mode = Mode(item, typeof(DetonateConflict));
                Common.RPG.Ability a = item.Abilities().FindAbility(mode);
                BaseConflict c = a.CreateConflict(soldier, inside[0], item, mode);
                c.TargetAddress = inside[0].Address().value;
                c.Compute();
                said += " cost=" + c.TimeUnits + " have=" + c.AttackerAvailableTU + " cast=" + a.CanCast(inside[0], new Optional<object>(c));
            });
            return said;
        }

        // ---- shared ----

        private static Entity Held(Entity soldier, Type conflict)
        {
            return soldier == null ? null : BattleOrders.Items(soldier).FirstOrDefault(i => Mode(i, conflict) != null);
        }

        private static string Mode(Entity item, Type conflict)
        {
            return BattleOrders.Modes(item).FirstOrDefault(m => item.Abilities().FindAbility(m).GetConflictType() == conflict);
        }

        private static BattleSoldier Holder(Type conflict) { return S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && Held(Body(s.Key), conflict) != null); }

        private static IEnumerable<bool> Take(int key)
        {
            Player().LinkToSelectedCombatant(Body(key));
            BattleRequestsMark();
            return Wait(0.6f);
        }

        /// <summary>Two clicks on a tile.</summary>
        private static IEnumerable<bool> Walk(Address to)
        {
            if (!to.isValid) { yield break; }
            Path(to, KeyCode.Mouse0);
            yield return true;
            Path(to, KeyCode.Mouse0);
            yield return true;
        }

        /// <summary>The item's button, then a click on the place or person it is for.</summary>
        private static IEnumerable<bool> Use(Entity soldier, Entity item, Address to, Entity who)
        {
            Type type = who == null ? typeof(PlantExplosiveConflict) : typeof(MedikitConflict);
            Do("use mode", () => W.HandleEvent(new StartOrUpdateForcedFireModeCommand(item, Mode(item, type))));
            foreach (bool b in Wait(0.3f)) { yield return b; }
            Hover(to, who);
            foreach (bool b in Wait(0.7f)) { yield return b; }
            Hover(to, who);
            Pick(who == null ? GCPickingReport.Context.Move : GCPickingReport.Context.Target, who, to, false);
            yield return true;
            if (!Asked()) { Do("stop aiming", () => W.HandleEvent(new StopForcedFireModeCommand())); }
        }
    }
}
#endif
