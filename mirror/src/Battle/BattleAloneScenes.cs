#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using Common.Boards.System;
using Common.Mechanics.Factions;
using Common.UI.Toasts;
using GroundCombat.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using X2Coop.Social;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.UI.Fragments;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only: a host who plays on after End turn, and a host whose friend does not see the battle.
    ///   -x2coop.battleClicks=6   "balone": the host's order takes its End turn back; the guest quits to the main menu
    ///                            from inside the battle, comes back with "Reload map" and quits again; the guest's aim target
    ///   -x2coop.battleClicks=7   "bblind": the guest cannot load the battle in the first round (guest also
    ///                            -x2coop.bwRefuse=1) and gets it in the second
    ///   -x2coop.battleReload=1   with 7, on both PCs, and -x2coop.failLoadAway=1 on the guest instead of bwRefuse: it presses
    ///                            "Reload map" in the round its load failed in; then the host stops sharing the battle for a while
    /// Words, waiting and chat lines as in BattleFixScenes.
    /// </summary>
    internal static partial class BattleClickScript
    {
        private const string AloneTest = "balone", BlindTest = "bblind";

        // ---- the host's eyes and hands ----

        private static readonly List<string> Toasts = new List<string>();

        private static void HearToast(ShowToastCommand __0) { if (__0 != null) { Toasts.Add(__0.Message); Tell("toast \"" + __0.Message + "\""); } }

        private static void Listen()
        {
            var h = new Harmony("x2coop.probe.alone");
            h.Patch(AccessTools.Method(typeof(GroundCombatUIStateSystem), "TryEndTurn"), postfix: new HarmonyMethod(typeof(BattleClickScript), nameof(CountEnds)));
            h.Patch(AccessTools.Method(typeof(ToastSystem), "ReceiveToastCommand"), prefix: new HarmonyMethod(typeof(BattleClickScript), nameof(HearToast)));
        }

        /// <summary>The text came up since the script began to listen, or stands on the screen from just before.</summary>
        private static bool Shown(World w, string text)
        {
            var now = Traverse.Create(w.GetSystem<ToastSystem>()).Field("_lastToastCommand").GetValue() as ShowToastCommand;
            return Toasts.Contains(text) || (now != null && now.Message == text);
        }

        private static bool HostWaits { get { return BattleOrders.View != null && BattleOrders.View.HostReady; } }

        private static string Here(World w)
        {
            return "round " + BattleOrders.Round(w) + ", players turn=" + BattleOrders.PlayersTurn(w) + ", host ready=" + HostWaits
                + ", guest ready=" + (BattleOrders.View != null && BattleOrders.View.GuestReady) + ", turns ended " + _ends
                + ", blind=" + BattleWatch.Blind + ", left=" + BattleWatch.Left;
        }

        private static Entity Chosen(Entity me) { return me.HasSelectedCombatant() ? me.SelectedCombatant().Value : null; }

        /// <summary>The soldier's portrait, then the crouch button. Counts when he did it.</summary>
        private static IEnumerable<bool> HostCrouches(World w, Entity e, List<string> saw)
        {
            Entity me = BattleOrders.Player(w);
            e.DeltaTimeUnits(100f);
            me.LinkToSelectedCombatant(e);
            foreach (bool b in Till(() => false, 0.7f)) { yield return b; }
            bool low = CrouchAct.IsCrouching(e), chosen = Equals(Chosen(me), e);
            string pressed = Press(p => p is CrouchActParameters && Equals(((CrouchActParameters)p).Actor, e));
            foreach (bool b in Till(() => CrouchAct.IsCrouching(e) != low && e.IsAnimationIdle(), 6f)) { yield return b; }
            saw.Add(Name(e) + ": selected=" + chosen + ", " + pressed + ", crouched " + low + " -> " + CrouchAct.IsCrouching(e));
            if (chosen && CrouchAct.IsCrouching(e) != low) { saw.Add("done"); }
        }

        /// <summary>What a right click on the ground gives.</summary>
        private static string TurnRound(World w, Entity e)
        {
            Board board = w.GetSystem<BoardSystem>().Board;
            Address from = e.Address().value;
            foreach (Address way in BattleOrders.Around)
            {
                int i = from.i + way.i * 2, j = from.j + way.j * 2;
                if (!Address.ComputeValidity(from.floor, i, j, board.BoardParam)) { continue; }
                var at = new Address(from.floor, i, j, board.BoardParam);
                if (!TurnAct.NeedsToTurnToFace(e, at)) { continue; }
                Do("right click", () => w.HandleEvent(new TurnToActParameters(e, at).CreateActCommand(true, false)));
                return "to " + Where(at);
            }
            return "no way to turn";
        }

        /// <summary>The friend does not see the battle: no tags, End turn stops at his soldiers, and they take the host's orders.</summary>
        private static IEnumerable<bool> HostHasAll(World w, List<Entity> men, List<Entity> his, string when)
        {
            Entity me = BattleOrders.Player(w), own = men.First(e => !his.Contains(e));
            Judge("no soldier to count as the friend's " + when, his.Count > 0 && BattleOrders.OfGuest().Count == 0 && !men.Any(BattleOrders.GuestCommands),
                his.Count + " are his while he is there, tags " + BattleOrders.OfGuest().Count + ", commanded " + men.Count(BattleOrders.GuestCommands));
            foreach (Entity e in men) { e.AddTurnStatus(his.Contains(e) ? TurnStatusComponent.Type.Unused : TurnStatusComponent.Type.Finished); }
            me.LinkToSelectedCombatant(own);
            yield return true;
            int ends = _ends;
            EndTurnButton(w, false);
            foreach (bool b in Till(() => _ends > ends, 1.5f)) { yield return b; }
            Judge("End turn to stop at a soldier of his who has done nothing " + when, _ends == ends && his.Contains(Chosen(me)), "turns ended " + (_ends - ends) + ", selected " + Name(Chosen(me)));
            if (_ends != ends) { yield break; }
            var saw = new List<string>();
            foreach (bool b in HostCrouches(w, his.First(e => e.GCCombatantMeta().CanCrouch()), saw)) { yield return b; }
            Judge("his soldier to take the host's order " + when, saw.Contains("done"), saw[0]);
        }

        // ---- "balone", host ----

        private static IEnumerable<bool> HostAlone()
        {
            World w = BattleOrders.BattleWorld();
            Listen();
            foreach (bool b in Till(() => BattleOrders.View != null && PartOf<GCTurnControlFragment>(w) != null, 15f)) { yield return b; }
            Entity me = BattleOrders.Player(w);
            List<Entity> men = me.Controlling().Where(e => e.IsCombatantConsciousOnBoard()).ToList(), his = men.Where(BattleOrders.GuestCommands).ToList();
            Judge("the host and the guest to have soldiers each", his.Count > 0 && his.Count < men.Count, his.Count + " of " + men.Count + " are the guest's");
            foreach (Entity e in men) { e.AddHitPoints(0f, 400f, 400f); }
            Entity own = men.First(e => !his.Contains(e) && e.GCCombatantMeta().CanCrouch());
            int round = BattleOrders.Round(w);
            foreach (bool b in Say("begin")) { yield return b; }
            foreach (bool b in Till(() => Heard("ready"), 60f)) { yield return b; }

            // ---- End turn, and then an order after all ----
            EndTurnButton(w, true);
            foreach (bool b in Till(() => HostWaits, 3f)) { yield return b; }
            foreach (bool b in Till(() => Shown(w, BattleWords.HostWaits), 1f)) { yield return b; }
            Judge("the host's End turn to wait for the guest and to say how to play on", HostWaits && _ends == 0 && Shown(w, BattleWords.HostWaits), Here(w));
            int facing = BattleOrders.Facing(own);
            string turned = TurnRound(w, own);
            foreach (bool b in Till(() => BattleOrders.Facing(own) != facing && own.IsAnimationIdle(), 5f)) { yield return b; }
            foreach (bool b in Till(() => false, 1f)) { yield return b; }
            Judge("a turn on the spot, which the game does by itself too, to leave the host's End turn as it is", BattleOrders.Facing(own) != facing && HostWaits && _ends == 0,
                turned + ", facing " + facing + " -> " + BattleOrders.Facing(own) + ", " + Here(w));
            var saw = new List<string>();
            foreach (bool b in HostCrouches(w, own, saw)) { yield return b; }
            foreach (bool b in Till(() => !HostWaits, 2f)) { yield return b; }
            Judge("the host's own order to be carried out and to take its End turn back", saw.Contains("done") && !HostWaits && _ends == 0 && Shown(w, BattleWords.HostPlaysOn), saw[0] + ", " + Here(w));
            foreach (bool b in Say("end your turn")) { yield return b; }
            foreach (bool b in Till(() => BattleOrders.View.GuestReady, 25f)) { yield return b; }
            foreach (bool b in Till(() => _ends > 0, 3f)) { yield return b; }
            Judge("the turn to stay the host's when the guest ends its own", BattleOrders.View.GuestReady && _ends == 0 && BattleOrders.PlayersTurn(w) && BattleOrders.Round(w) == round, Here(w));
            foreach (bool b in Say("keep playing")) { yield return b; }
            foreach (bool b in Till(() => !BattleOrders.View.GuestReady, 12f)) { yield return b; }

            // ---- the guest quits to the main menu while the host waits for it ----
            EndTurnButton(w, true);
            foreach (bool b in Till(() => HostWaits, 3f)) { yield return b; }
            bool waited = HostWaits;
            foreach (bool b in Say("leave now")) { yield return b; }
            foreach (bool b in Till(() => BattleWatch.Blind, 40f)) { yield return b; }
            foreach (bool b in Till(() => !HostWaits && Shown(w, BattleWords.Alone(true, true)), 3f)) { yield return b; }
            Judge("the host to be told that the guest left the battle", BattleWatch.Blind && BattleWatch.Left && SocialLink.Peer >= 0 && Shown(w, BattleWords.Alone(true, true)), Here(w) + ", connected=" + (SocialLink.Peer >= 0));
            Judge("the End turn that waited for it to be taken back", waited && !HostWaits && _ends == 0 && BattleOrders.PlayersTurn(w) && BattleOrders.Round(w) == round, "waited=" + waited + ", " + Here(w));
            foreach (bool b in Till(() => UI.CoopPanel.TitleNow == "Your friend is not in this battle.", 2f)) { yield return b; }
            Judge("F6 to say so as well", UI.CoopPanel.TitleNow == "Your friend is not in this battle.", "\"" + UI.CoopPanel.TitleNow + "\"");
            foreach (bool b in HostHasAll(w, men, his, "after it left")) { yield return b; }
            foreach (bool b in Till(() => false, 5f)) { yield return b; }
            Judge("no copy to go to a guest who left", BattleWatch.Blind && !BattleWatch.Asked && !MirrorState.HostJoinFreeze && BattleWatch.Ready(w), Here(w) + ", could be sent=" + BattleWatch.Ready(w));

            // ---- and comes back ----
            foreach (bool b in Say("come back")) { yield return b; }
            foreach (bool b in Till(() => Heard("back in the battle"), 90f)) { yield return b; }
            Judge("the guest to be back in the battle after Reload map", Heard("back in the battle") && !BattleWatch.Blind && !BattleWatch.Left && BattleWatch.Open, Here(w));
            Judge("its soldiers to be its own again", his.Count(BattleOrders.GuestCommands) == his.Count && BattleOrders.OfGuest().Count == his.Count, his.Count(BattleOrders.GuestCommands) + " of " + his.Count + ", tags " + BattleOrders.OfGuest().Count);

            // ---- the second time the host just ends the turn ----
            foreach (bool b in Say("leave again")) { yield return b; }
            foreach (bool b in Till(() => BattleWatch.Blind, 40f)) { yield return b; }
            bool alone = BattleWatch.Blind;
            for (int n = 0; n < 6 && _ends == 0; n++) { EndTurnButton(w, true); foreach (bool b in Till(() => _ends > 0, 0.5f)) { yield return b; } }
            Judge("End turn not to wait for a guest who left", alone && _ends == 1, "blind=" + alone + ", " + Here(w));
        }

        // ---- "balone", guest ----

        private static Common.Screens.ScreenManager<GameScreens> Screens { get { return XenonautsMain.Instance == null ? null : XenonautsMain.Instance.ScreenManager; } }

        private static bool AtMenu { get { return Screens != null && !Screens.IsTransitioning && Screens.CurrentScreen == GameScreens.MainMenu; } }

        private static string Place() { return (Screens == null ? "no screen" : Screens.CurrentScreen + (Screens.IsTransitioning ? " moving" : "")) + ", mirror " + MirrorState.Mode + ", session " + SessionClient.Status + ", F6 \"" + UI.CoopPanel.TitleNow + "\""; }

        /// <summary>The pause menu's Quit to the main menu.</summary>
        private static IEnumerable<bool> QuitToMenu(string when)
        {
            bool taken = false;
            for (int n = 0; n < 20 && !taken; n++)
            {
                Do("quit to the main menu", () => taken = Screens.RequestMoveTo(GameScreens.MainMenu, null, true));
                foreach (bool b in Till(() => false, 0.5f)) { yield return b; }
            }
            foreach (bool b in Till(() => AtMenu && MirrorState.Mode == MirrorMode.Detached, 30f)) { yield return b; }
            Judge("the guest to be in its main menu and still connected " + when, taken && AtMenu && MirrorState.Mode == MirrorMode.Detached && SocialLink.Peer >= 0, "accepted=" + taken + ", " + Place());
        }

        private static readonly FieldInfo AimAt = AccessTools.Field(typeof(SelectionFrameFragment), "_temporaryTarget");

        /// <summary>
        /// The battle screen makes its aim target when it opens. Here it makes a new one on a running copy, as it does for a
        /// guest who got the copy while the soldiers were being placed.
        /// </summary>
        private static void NewAimTarget()
        {
            var frame = PartOf<SelectionFrameFragment>(W);
            var old = AimAt.GetValue(frame) as Entity;
            Traverse t = Traverse.Create(frame);
            object player = t.Property("Player").GetValue(), board = t.Property("BoardSystem").GetValue();
            Do("new aim target", () =>
            {
                AimAt.SetValue(frame, null);
                AccessTools.Method(typeof(SelectionFrameFragment), "Enable").Invoke(frame, new[] { player, board });
            });
            var aim = AimAt.GetValue(frame) as Entity;
            var map = Replication.StateApplier.Map;
            bool made = aim != null && aim.IsAlive() && !ReferenceEquals(aim, old);
            Judge("the guest's new aim target to be listed as its own", made && map != null && map.IsLocal(aim.ID),
                "target " + (aim == null ? "none" : aim.ID.ToString()) + ", before " + (old == null ? "none" : old.ID.ToString()) + ", the save's numbers end at " + (map == null ? -1 : map.BaselineAllocated)
                + (made && map != null && aim.ID >= map.BaselineAllocated ? " (above them: this proves nothing)" : string.Empty));
        }

        private static IEnumerable<bool> GuestOrders(int who, string when)
        {
            foreach (bool b in Take(who)) { yield return b; }
            bool low = Me(who).Crouched;
            string pressed = Press(p => p is CrouchActParameters);
            yield return true;
            bool asked = Asked();
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => Me(who).Crouched != low, 3f)) { yield return b; }
            Judge("a soldier of the guest to take an order " + when, asked && Code() == BattleCode.Done && Me(who).Crouched != low, pressed + (asked ? ", asked, " : ", no order, ") + Code() + ", " + State());
        }

        private static bool Playing { get { return BattleClicks.Commanding && S != null && S.PlayersTurn && Ui() == "PlayerControl"; } }

        private static int First() { return S == null ? 0 : S.Soldiers.Where(s => s.Yours && s.Able && s.Time > 12).Select(s => s.Key).FirstOrDefault(); }

        private static IEnumerable<bool> GuestAlone()
        {
            foreach (bool b in Till(() => Playing && Heard("begin"), 250f)) { yield return b; }
            _until = Time.realtimeSinceStartup + 170f;
            int who = First();
            Judge("the guest to command soldiers in the battle", who != 0 && Heard("begin"), "watching=" + BattleMirror.Watching + ", " + State());
            if (who == 0) { yield break; }
            int round = S.Round;
            foreach (bool b in Till(() => false, 1.5f)) { yield return b; } // until the applier has taken stock of the new copy
            NewAimTarget();
            foreach (bool b in Say("ready")) { yield return b; }
            foreach (bool b in Till(() => Heard("end your turn"), 40f)) { yield return b; }
            foreach (bool b in Vote()) { yield return b; }
            foreach (bool b in Till(() => Heard("keep playing"), 20f)) { yield return b; }
            Judge("the turn to go on after the guest's End turn, because the host plays on", Heard("keep playing") && Voted && !S.HostReady && S.PlayersTurn && S.Round == round, State());
            if (Voted) { EndTurnButton(W, true); }
            foreach (bool b in Till(() => !Voted, 5f)) { yield return b; }

            foreach (bool b in Till(() => Heard("leave now") && S.HostReady, 25f)) { yield return b; }
            foreach (bool b in QuitToMenu("after it quit from the battle")) { yield return b; }
            foreach (bool b in Till(() => Heard("come back"), 60f)) { yield return b; }
            Judge("nothing to pull the guest out of the main menu", Heard("come back") && AtMenu && MirrorState.Mode == MirrorMode.Detached, Place());
            Do("reload map", () => AccessTools.Method(typeof(UI.CoopPanel), "OnReloadClicked").Invoke(null, null));
            foreach (bool b in Till(() => Playing, 80f)) { yield return b; }
            Judge("Reload map to bring the guest back into the same battle and round", Playing && S.Round == round, Place() + ", " + State());
            foreach (bool b in GuestOrders(who, "after coming back")) { yield return b; }
            foreach (bool b in Say("back in the battle")) { yield return b; }

            foreach (bool b in Till(() => Heard("leave again"), 25f)) { yield return b; }
            foreach (bool b in QuitToMenu("the second time")) { yield return b; }
            foreach (bool b in Till(() => false, 5f)) { yield return b; }
            Judge("the guest to be left in the main menu while the battle goes on", AtMenu && MirrorState.Mode == MirrorMode.Detached, Place());
        }

        // ---- "bblind" ----

        private static IEnumerable<bool> HostBlind()
        {
            World w = BattleOrders.BattleWorld();
            Listen();
            foreach (bool b in Till(() => BattleWatch.Blind && Shown(w, BattleWords.Alone(false, true)), 3f)) { yield return b; }
            Judge("the host to be told that its friend cannot see the battle", BattleWatch.Blind && !BattleWatch.Left && Shown(w, BattleWords.Alone(false, true)), Here(w));
            if (Reloads) { foreach (bool b in HostReload(w)) { yield return b; } yield break; }
            foreach (bool b in Till(() => BattleOrders.View != null && PartOf<GCTurnControlFragment>(w) != null, 15f)) { yield return b; }
            Entity me = BattleOrders.Player(w);
            List<Entity> men = me.Controlling().Where(e => e.IsCombatantConsciousOnBoard()).ToList();
            List<Entity> his = men.Where(e => BattleOrders.View.Soldiers.Any(s => s.Yours && s.Id == e.ID)).ToList();
            foreach (Entity e in men) { e.AddHitPoints(0f, 400f, 400f); }
            // A short alien turn: three of them are left, far away and too tough for the mission to end by chance.
            List<Entity> aliens = w.GetPlayer(XenonautsConstants.Players.ALIEN).Controlling().Where(e => e.IsCombatantConsciousOnBoard())
                .OrderByDescending(e => men.Min(m => (m.Address().value.position - e.Address().value.position).sqrMagnitude)).ToList();
            foreach (Entity e in aliens.Take(3)) { e.AddHitPoints(0f, 400f, 400f); }
            foreach (Entity e in aliens.Skip(3)) { e.HitPointsToMinimum(); foreach (bool b in Till(() => false, 0.3f)) { yield return b; } }
            var acts = w.GetSystem<ActionSystem>();
            foreach (bool b in Till(() => !acts.IsBusy && acts.IsEmpty, 12f)) { yield return b; }
            foreach (bool b in HostHasAll(w, men, his, "while he cannot see")) { yield return b; }

            int round = BattleOrders.Round(w);
            for (int n = 0; n < 6 && _ends == 0; n++) { EndTurnButton(w, true); foreach (bool b in Till(() => _ends > 0, 0.5f)) { yield return b; } }
            Judge("End turn not to wait for a friend who cannot see", _ends == 1, Here(w));
            foreach (bool b in Till(() => BattleOrders.Round(w) > round && BattleOrders.PlayersTurn(w) && Heard("in the battle"), 130f)) { yield return b; }
            Judge("the next round's copy to bring the friend in", Heard("in the battle") && BattleOrders.Round(w) == round + 1 && !BattleWatch.Blind, Here(w));
            Judge("his soldiers to be his own again", his.Where(e => e.IsCombatantConsciousOnBoard()).All(BattleOrders.GuestCommands) && BattleOrders.OfGuest().Count > 0, his.Count(BattleOrders.GuestCommands) + " of " + his.Count + ", tags " + BattleOrders.OfGuest().Count);

            // ---- a copy that fails while End turn waits for him ----
            Toasts.Clear();
            EndTurnButton(w, true);
            foreach (bool b in Till(() => HostWaits, 3f)) { yield return b; }
            bool waited = HostWaits;
            BattleWatch.NoteFailed("test"); // as when no answer comes in time
            foreach (bool b in Till(() => !HostWaits && Shown(w, BattleWords.Alone(false, true)), 3f)) { yield return b; }
            foreach (bool b in Till(() => _ends > 1, 1.5f)) { yield return b; }
            Judge("an End turn that waited to be taken back when the friend loses sight of the battle", waited && !HostWaits && _ends == 1 && BattleOrders.PlayersTurn(w) && Shown(w, BattleWords.Alone(false, true)), "waited=" + waited + ", " + Here(w));
        }

        private static IEnumerable<bool> GuestBlind()
        {
            if (Reloads) { foreach (bool b in GuestReload()) { yield return b; } yield break; }
            foreach (bool b in Till(() => Playing, 250f)) { yield return b; }
            _until = Time.realtimeSinceStartup + 60f;
            int who = First();
            Judge("the battle to be on the guest's screen in the second round, not the first", Playing && S.Round == 2 && who != 0, Place() + ", " + State());
            if (who == 0) { yield break; }
            foreach (bool b in GuestOrders(who, "in the second round")) { yield return b; }
            foreach (bool b in Say("in the battle")) { yield return b; }
        }

        // ---- "bblind" with battleReload ----

        private const string Follows = "In the battle with your friend.", Waits = "Your friend is in the mission.", NoLoad = "The campaign could not be loaded.";

        private static bool Reloads { get { return DebugSettings.GetInt("battleReload", 0) != 0; } }

        private static bool Reads(string title) { return UI.CoopPanel.TitleNow == title; }

        private static IEnumerable<bool> HostReload(World w)
        {
            int round = BattleOrders.Round(w);
            foreach (bool b in Say("press reload")) { yield return b; }
            foreach (bool b in Till(() => Heard("in the battle"), 110f)) { yield return b; }
            Judge("Reload map to bring the friend in while the round is the same", Heard("in the battle") && BattleWatch.Open && !BattleWatch.Blind && BattleOrders.Round(w) == round, Here(w));
            BattleSwitches.SetWatch(false);
            foreach (bool b in Say("not shown")) { yield return b; }
            foreach (bool b in Till(() => Heard("read it"), 20f)) { yield return b; }
            Judge("nothing to be sent of a battle that is not shared", Heard("read it") && !BattleWatch.Open && !BattleWatch.Asked, "open=" + BattleWatch.Open + ", asked=" + BattleWatch.Asked);
            BattleSwitches.SetWatch(true);
            foreach (bool b in Till(() => Heard("live again"), 60f)) { yield return b; }
            Judge("the friend to be back once it is shared again", Heard("live again") && BattleWatch.Open && !BattleWatch.Blind, Here(w));
        }

        private static IEnumerable<bool> GuestReload()
        {
            foreach (bool b in Till(() => Heard("press reload"), 250f)) { yield return b; }
            _until = Time.realtimeSinceStartup + 220f;
            foreach (bool b in Till(() => Reads(NoLoad), 5f)) { yield return b; }
            Judge("F6 to say that the battle could not be loaded", Heard("press reload") && Reads(NoLoad), Place());
            foreach (bool b in Till(() => Screens != null && !Screens.IsTransitioning, 60f)) { yield return b; } // the load that was given up goes on
            Do("reload map", () => AccessTools.Method(typeof(UI.CoopPanel), "OnReloadClicked").Invoke(null, null));
            foreach (bool b in Till(() => BattleMirror.Watching && Reads(Follows), 80f)) { yield return b; }
            Judge("Reload map to bring the battle", BattleMirror.Watching && Reads(Follows), Place());
            foreach (bool b in Say("in the battle")) { yield return b; }
            foreach (bool b in Till(() => Heard("not shown"), 20f)) { yield return b; }
            foreach (bool b in Till(() => Reads(Waits), 5f)) { yield return b; }
            Judge("F6 not to call a battle live that stands still", Heard("not shown") && BattleMirror.Watching && Reads(Waits), Place());
            foreach (bool b in Say("read it")) { yield return b; }
            foreach (bool b in Till(() => BattleMirror.Watching && Reads(Follows), 60f)) { yield return b; }
            Judge("F6 to say so again with the next copy", BattleMirror.Watching && Reads(Follows), Place());
            foreach (bool b in Say("live again")) { yield return b; }
        }
    }
}
#endif
