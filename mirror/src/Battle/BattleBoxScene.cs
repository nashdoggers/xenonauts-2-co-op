#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.FSM.Events;
using Common.Scripts;
using Common.Systems;
using Common.UI.DataStructures;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.UI.Elements;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.UI.Fragments;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only.
    ///   -x2coop.battleClicks=21   "bbox": the host's menus while the guest's soldier walks. Both save clicks are answered
    ///                             with a text and leave the menu open; a guest's order and the end of the turn wait
    ///                             while the host has a yes/no box open
    /// No save is written: every question is answered with No. Words and chat lines as in BattleFixScenes.
    /// </summary>
    internal static partial class BattleClickScript
    {
        private const string BoxTest = "bbox";
        private const int BoxPlan = 21;

        // ---- host ----

        private static GroundCombatUIState HostUi(World w) { return w.GetSystem<GroundCombatUIStateSystem>().StateAccessor(); }

        private static void MenuClick<T>(World w, string method) where T : UnityEngine.Object
        {
            Do(method, () =>
            {
                T menu = PartOf<T>(w);
                if (menu == null) { throw new Exception(typeof(T).Name + " is not on the screen"); }
                System.Reflection.MethodInfo m = AccessTools.Method(typeof(T), method);
                m.Invoke(menu, new object[m.GetParameters().Length]);
            });
        }

        private static void No(DialogSystem box)
        {
            Do("no", () =>
            {
                var open = (System.Collections.IList)AccessTools.Field(typeof(DialogSystem), "_controllerStack").GetValue(box);
                ((IDialogBoxResolver)open[open.Count - 1]).Resolve(DialogSystem.CANCEL);
            });
        }

        /// <summary>The guest's soldier walks, and in the middle of it the host clicks to save.</summary>
        private static IEnumerable<bool> SaveWhileHeWalks<T>(World w, List<Entity> his, string method, string ask) where T : UnityEngine.Object
        {
            DialogSystem box = w.GetSystem<DialogSystem>();
            GroundCombatUIState menu = HostUi(w);
            foreach (Entity e in his) { e.DeltaTimeUnits(100f); }
            Toasts.Clear();
            foreach (bool b in Say(ask)) { yield return b; }
            foreach (bool b in Till(() => BattleOrders.Running && w.GetSystem<ActionSystem>().IsBusy, 25f)) { yield return b; }
            bool walks = BattleOrders.Running;
            MenuClick<T>(w, method);
            string text = BattleWords.NotSaved(true);
            foreach (bool b in Till(() => Toasts.Contains(text), 1f)) { yield return b; }
            Judge(method + " during the guest's walk to say why not, with the menu still open", walks && Toasts.Contains(text) && !box.Active && HostUi(w) == menu,
                "walking=" + walks + ", question=" + box.Active + ", screen " + menu + " -> " + HostUi(w) + ", told: " + string.Join(" / ", Toasts));
            foreach (bool b in Till(() => Heard(ask + ": done") && !BattleOrders.Running && !w.GetSystem<ActionSystem>().IsBusy, 25f)) { yield return b; }
        }

        private static IEnumerable<bool> HostBoxes()
        {
            World w = BattleOrders.BattleWorld();
            Listen();
            foreach (bool b in Till(() => BattleOrders.View != null && PartOf<GCTurnControlFragment>(w) != null, 15f)) { yield return b; }
            List<Entity> men = BattleOrders.Player(w).Controlling().Where(e => e.IsCombatantConsciousOnBoard()).ToList(), his = men.Where(BattleOrders.GuestCommands).ToList();
            foreach (Entity e in men) { e.AddHitPoints(0f, 400f, 400f); }
            DialogSystem box = w.GetSystem<DialogSystem>();
            foreach (bool b in Say("begin")) { yield return b; }
            foreach (bool b in Till(() => Heard("ready"), 60f)) { yield return b; }

            // ---- a question is open: the guest's order waits ----
            Do("pause menu", () => w.QueueTrigger(GroundCombatUITrigger.Pause));
            foreach (bool b in Till(() => PartOf<PauseMenuElement>(w) != null && HostUi(w) == GroundCombatUIState.PauseMenu, 5f)) { yield return b; }
            MenuClick<PauseMenuElement>(w, "SaveAndQuit");
            foreach (bool b in Till(() => box.Active, 2f)) { yield return b; }
            Judge("Save and quit to ask as always when nobody moves", box.Active && !Toasts.Any(t => t.StartsWith("Not saved", StringComparison.Ordinal)), "question=" + box.Active + ", screen " + HostUi(w) + ", told: " + string.Join(" / ", Toasts));
            foreach (bool b in Say("a question is open")) { yield return b; }
            foreach (bool b in Till(() => Heard("refused"), 30f)) { yield return b; }
            Judge("nobody to have moved behind the question", Heard("refused") && box.Active && !BattleOrders.Running, "question=" + box.Active);
            if (box.Active) { No(box); }
            foreach (bool b in Till(() => !box.Active, 3f)) { yield return b; }

            // ---- the two save clicks while he walks ----
            foreach (bool b in SaveWhileHeWalks<PauseMenuElement>(w, his, "SaveAndQuit", "walk")) { yield return b; }
            Do("save menu", () => w.QueueTrigger(GroundCombatUITrigger.MoveTo, (IUIParameters)null, GroundCombatUIState.SaveMenu));
            foreach (bool b in Till(() => PartOf<GCSaveMenuElement>(w) != null && HostUi(w) == GroundCombatUIState.SaveMenu, 5f)) { yield return b; }
            foreach (bool b in SaveWhileHeWalks<GCSaveMenuElement>(w, his, "SaveSaveGameFirstPass", "walk again")) { yield return b; }
            Do("back", () => w.QueueTrigger(GroundCombatUITrigger.Return));
            foreach (bool b in Till(() => HostUi(w) == GroundCombatUIState.PauseMenu, 5f)) { yield return b; }
            Do("back", () => w.QueueTrigger(GroundCombatUITrigger.Return));
            foreach (bool b in Till(() => HostUi(w) == GroundCombatUIState.PlayerControl, 5f)) { yield return b; }

            // ---- both are ready, but the host is reading a question ----
            EndTurnButton(w, true);
            foreach (bool b in Till(() => HostWaits, 3f)) { yield return b; }
            Do("pause menu", () => w.QueueTrigger(GroundCombatUITrigger.Pause));
            foreach (bool b in Till(() => PartOf<PauseMenuElement>(w) != null && HostUi(w) == GroundCombatUIState.PauseMenu, 5f)) { yield return b; }
            MenuClick<PauseMenuElement>(w, "SaveAndQuit");
            foreach (bool b in Till(() => box.Active, 2f)) { yield return b; }
            foreach (bool b in Say("end your turn")) { yield return b; }
            foreach (bool b in Till(() => BattleOrders.View.GuestReady, 25f)) { yield return b; }
            foreach (bool b in Till(() => _ends > 0, 3f)) { yield return b; }
            Judge("the turn not to end behind the question", HostWaits && BattleOrders.View.GuestReady && box.Active && _ends == 0 && BattleOrders.PlayersTurn(w), "question=" + box.Active + ", " + Here(w));
            if (box.Active) { No(box); }
            foreach (bool b in Till(() => _ends > 0, 5f)) { yield return b; }
            Judge("the turn to end once the question is answered", _ends == 1, Here(w));
        }

        // ---- guest ----

        private static IEnumerable<bool> WalkFor(int who, string ask)
        {
            foreach (bool b in Till(() => Heard(ask), 45f)) { yield return b; }
            foreach (bool b in Till(() => Me(who).Time > 40, 3f)) { yield return b; }
            foreach (bool b in Take(who)) { yield return b; }
            BattleSoldier from = Me(who);
            foreach (int far in new[] { 5, 4, 3 })
            {
                foreach (Common.Boards.Address way in BattleOrders.Around)
                {
                    if (Asked()) { break; }
                    foreach (bool b in Walk(Tile(from, way, far))) { yield return b; }
                }
            }
            bool asked = Asked();
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => Me(who).I != from.I || Me(who).J != from.J, 3f)) { yield return b; }
            Judge("the soldier to walk behind the host's menu (" + ask + ")", asked && (Me(who).I != from.I || Me(who).J != from.J), (asked ? "asked, " : "no order, ") + Code() + ", " + Show(from) + " -> " + Show(Me(who)));
            foreach (bool b in Say(ask + ": done")) { yield return b; }
        }

        private static IEnumerable<bool> GuestBoxes()
        {
            foreach (bool b in Till(() => Playing && Heard("begin"), 250f)) { yield return b; }
            _until = Time.realtimeSinceStartup + 170f;
            int who = First();
            Judge("the guest to command soldiers in the battle", who != 0 && Heard("begin"), "watching=" + BattleMirror.Watching + ", " + State());
            if (who == 0) { yield break; }
            foreach (bool b in Say("ready")) { yield return b; }

            foreach (bool b in Till(() => Heard("a question is open"), 40f)) { yield return b; }
            foreach (bool b in Take(who)) { yield return b; }
            bool low = Me(who).Crouched;
            string pressed = Press(p => p is CrouchActParameters);
            yield return true;
            bool asked = Asked();
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => Me(who).Crouched != low, 1f)) { yield return b; }
            Judge("an order to be refused while the host has a question open", asked && Code() == BattleCode.HostDeciding && Me(who).Crouched == low,
                pressed + (asked ? ", asked, " : ", no order, ") + Code() + ", told: " + BattleClicks.Line);
            foreach (bool b in Say("refused")) { yield return b; }

            foreach (bool b in WalkFor(who, "walk")) { yield return b; }
            foreach (bool b in WalkFor(who, "walk again")) { yield return b; }
            foreach (bool b in Till(() => Heard("end your turn"), 40f)) { yield return b; }
            foreach (bool b in Vote()) { yield return b; }
            Judge("the guest to be ready, with the turn still open", Voted && S.PlayersTurn, State());
        }
    }
}
#endif
