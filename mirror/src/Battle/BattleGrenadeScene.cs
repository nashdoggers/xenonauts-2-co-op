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
using Xenonauts.GroundCombat.Components.Groups;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only (-x2coop.battleClicks=3): the guest's soldiers throw one grenade of each kind and plant a
    /// charge, to see (pic-*.png) and to count what the guest is shown.
    /// </summary>
    internal static partial class BattleClickScript
    {
        private static readonly string[] Thrown = { "item/weapon/grenade_smoke", "item/weapon/grenade_flashbang", "item/weapon/grenade_frag" };
        private const string Charge = "item/weapon/c4_charge";

        private static IEnumerable<bool> RunHostGrenades()
        {
            World w = BattleOrders.BattleWorld();
            List<Entity> men = BattleOrders.Player(w).Controlling().Where(e => e.IsCombatantConsciousOnBoard() && e.GCCombatantMeta().CanBeHealed()).ToList();
            List<Entity> his = men.Where(BattleOrders.GuestCommands).ToList();
            Check("scene: the guest has four soldiers", his.Count >= 4, his.Count + " of " + men.Count);
            foreach (Entity e in men) { e.AddHitPoints(0f, 400f, 400f); }
            for (int i = 0; i < his.Count && i < 4; i++) { Hand(w, his[i], i < Thrown.Length ? Thrown[i] : Charge); }
            float from = Time.realtimeSinceStartup;
            while (!(BattleOrders.View != null && BattleOrders.View.GuestReady) && Time.realtimeSinceStartup - from < 110f)
            {
                foreach (Entity e in his.Where(e => e.IsCombatantConsciousOnBoard() && e.IsAnimationIdle() && e.TimeUnits().Value < 60f)) { e.DeltaTimeUnits(100f); }
                yield return true;
            }
            Check("the host told of throws, blasts and words", BattleBlasts.Sent >= 6 && BattleBlasts.Failed == 0, "sent " + BattleBlasts.Sent + ", failed " + BattleBlasts.Failed);
        }

        private static Entity Second(int who)
        {
            Entity e = Body(who);
            return e == null ? null : e.InventorySlots().GetInventoryOfSlot(CombatantSlots.Secondary()).FirstOrDefault();
        }

        private static IEnumerable<bool> RunGuestGrenades()
        {
            foreach (string what in Thrown.Concat(new[] { Charge })) { Do("load " + what, () => AssetReference.ContentManager.Load(AssetDescriptor.Construct<Template>(what, GameScreens.GroundCombat))); }
            Func<List<BattleSoldier>> throwers = () => S.Soldiers.Where(s => s.Yours && s.Able && Second(s.Key) != null && Mode(Second(s.Key), typeof(ThrowingConflict)) != null).ToList();
            float from = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - from < 40f && (throwers().Count < Thrown.Length || Holder(typeof(PlantExplosiveConflict)).Key == 0)) { yield return true; }
            Check("the guest sees the grenades and the charge", throwers().Count >= Thrown.Length && Holder(typeof(PlantExplosiveConflict)).Key != 0, throwers().Count + " grenades");

            foreach (BattleSoldier s in throwers())
            {
                int who = s.Key, shown = BattleBlasts.Shown, failed = BattleBlasts.Failed;
                Entity item = Second(who);
                string name = item.Name()?.value, tried = string.Empty;
                foreach (bool b in Take(who)) { yield return b; }
                for (int n = 0; n < 8 && Code() != BattleCode.Done; n++)
                {
                    Address to = Tile(Me(who), BattleOrders.Around[n], 4);
                    if (!to.isValid) { continue; }
                    BattleRequestsMark();
                    Do("aim", () => W.HandleEvent(new StartOrUpdateForcedFireModeCommand(item, Mode(item, typeof(ThrowingConflict)))));
                    foreach (bool b in Wait(0.3f)) { yield return b; }
                    Hover(to, null);
                    foreach (bool b in Wait(0.7f)) { yield return b; }
                    Hover(to, null);
                    Pick(GCPickingReport.Context.Move, null, to, false);
                    yield return true;
                    if (!Asked()) { tried += "no order (" + Aim(Body(who)) + ") "; Do("stop aiming", () => W.HandleEvent(new StopForcedFireModeCommand())); continue; }
                    foreach (bool b in Answer()) { yield return b; }
                    tried += Code() + " ";
                }
                foreach (bool b in Wait(4f)) { yield return b; }
                Check("the guest throws and is shown: " + name, Code() == BattleCode.Done && BattleBlasts.Shown >= shown + 2 && BattleBlasts.Failed == failed,
                    tried + "shown " + (BattleBlasts.Shown - shown) + ", failed " + (BattleBlasts.Failed - failed));
            }

            BattleSoldier bearer = Holder(typeof(PlantExplosiveConflict));
            if (bearer.Key != 0)
            {
                foreach (bool b in Take(bearer.Key)) { yield return b; }
                for (int n = 0; n < 8 && Code() != BattleCode.Done; n++)
                {
                    Address to = Tile(Me(bearer.Key), BattleOrders.Around[n], 1);
                    if (!to.isValid) { continue; }
                    BattleRequestsMark();
                    foreach (bool b in Use(Body(bearer.Key), Held(Body(bearer.Key), typeof(PlantExplosiveConflict)), to, null)) { yield return b; }
                    if (Asked()) { foreach (bool b in Answer()) { yield return b; } }
                }
                foreach (bool b in Wait(6f)) { yield return b; }
                List<GameObject> lie = W.FindGroup<ProjectilesGroup>().Select(BattleCues.Body).Where(g => g != null).ToList();
                Check("the planted charge lies there for the guest to see", lie.Count(g => g.activeSelf) == 1, Code() + " bodies=" + lie.Count + " shown=" + lie.Count(g => g.activeSelf));
            }
            BattleRequestsMark();
            Do("end turn button", () => AccessTools.Method(typeof(GCTurnControlFragment), "HandleEndTurn").Invoke(Part<GCTurnControlFragment>(), new object[] { true }));
            foreach (bool b in Until(() => S != null && S.GuestReady)) { yield return b; }
        }
    }
}
#endif
