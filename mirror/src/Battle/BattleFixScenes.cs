#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using Common.Boards.System;
using Common.Mechanics.Factions;
using Common.RPG;
using Common.Scripts;
using Common.Systems;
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
using Xenonauts.GroundCombat.Boards.Natures;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Picking;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.UI.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only: the battle fixes of 0.2.0, tried in the running game.
    ///   -x2coop.battleClicks=4   "bvote": End turn votes, a walk into the dark, the guest's soldiers after the host's
    ///                            End turn, and what the guest reads once its soldiers have fallen
    ///   -x2coop.battleClicks=5   "bmind": a guest joins a battle in which an alien controls a soldier's mind, then
    ///                            clicks a soldier and a vehicle of its own and gives each an order
    ///                            (host also -x2coop.battleProbeAlone=1; start the guest at "bmind: ready for the guest")
    ///   -x2coop.battleClicks=6, 7: BattleAloneScenes.cs; 21: BattleBoxScene.cs; 22: BattleLoadScene.cs
    /// Each check is one line, "name: ok ..." or "name: WRONG expected ..., got ...", and each PC ends with
    /// "name: end ok=n wrong=n". Buttons are the game's own. The two PCs wait for each other by chat lines.
    /// </summary>
    internal static partial class BattleClickScript
    {
        private const string Votes = "bvote", Minds = "bmind";

        private static int Plan { get { return DebugSettings.GetInt("battleClicks", 0); } }

        /// <summary>One of the scripts in this file or BattleAloneScenes, which bring their own waiting and their own words.</summary>
        internal static bool Fixes { get { return (Plan >= 4 && Plan <= 7) || Plan == BoxPlan || Plan == LoadPlan; } }

        private static IEnumerable<bool> RunHostFixes()
        {
            if (Plan == BoxPlan) { return Judged(BoxTest, 220f, HostBoxes()); }
            if (Plan == LoadPlan) { return Judged(LoadTest, 545f, HostLoads()); }
            return Plan == 4 ? Judged(Votes, 190f, HostVotes()) : Plan == 5 ? Judged(Minds, 290f, HostMind())
                : Plan == 6 ? Judged(AloneTest, 170f, HostAlone()) : Judged(BlindTest, 180f, HostBlind());
        }

        private static IEnumerable<bool> RunGuestFixes()
        {
            if (Plan == BoxPlan) { return Judged(BoxTest, 260f, GuestBoxes()); }
            if (Plan == LoadPlan) { return Judged(LoadTest, 260f, GuestLoads()); }
            return Plan == 4 ? Judged(Votes, 260f, GuestVotes()) : Plan == 5 ? Judged(Minds, 240f, GuestMind())
                : Plan == 6 ? Judged(AloneTest, 260f, GuestAlone()) : Judged(BlindTest, 260f, GuestBlind());
        }

        // ---- judging ----

        private static string _test;
        private static int _right, _wrong;
        private static float _until;

        private static void Judge(string expected, bool ok, string got)
        {
            if (ok) { _right++; } else { _wrong++; }
            BattleProbe.Count(ok);
            Log.Info(_test + (ok ? ": ok " + expected + " (" + got + ")" : ": WRONG expected " + expected + ", got " + got));
        }

        private static void Tell(string note) { Log.Info(_test + ": note " + note); }

        /// <summary>Runs the steps to the end line whatever happens to them. The host leaves the battle last.</summary>
        private static IEnumerable<bool> Judged(string name, float limit, IEnumerable<bool> steps)
        {
            _test = name;
            _until = Time.realtimeSinceStartup + limit;
            using (IEnumerator<bool> step = steps.GetEnumerator())
            {
                while (true)
                {
                    bool more;
                    try { more = step.MoveNext(); }
                    catch (Exception ex)
                    {
                        Log.Exception(name, ex);
                        Judge("every step to run", false, ex.GetType().Name + ": " + ex.Message);
                        more = false;
                    }
                    if (!more) { break; }
                    yield return true;
                }
            }
            Log.Info(name + ": end ok=" + _right + " wrong=" + _wrong);
            _until = Time.realtimeSinceStartup + 25f;
            if (!SocialLink.IsHost) { foreach (bool b in Say("guest is through")) { yield return b; } }
            else { foreach (bool b in Till(() => SocialLink.Peer < 0 || Heard("guest is through"), 25f)) { yield return b; } }
        }

        /// <summary>Waits for something, never past the end of the whole script.</summary>
        private static IEnumerable<bool> Till(Func<bool> seen, float seconds)
        {
            float to = Mathf.Min(Time.realtimeSinceStartup + seconds, _until);
            while (!seen() && Time.realtimeSinceStartup < to) { yield return true; }
        }

        // ---- the other PC ----

        private static IEnumerable<bool> Say(string what)
        {
            for (int n = 0; n < 5 && !SocialLink.Say(what); n++) { foreach (bool b in Till(() => false, 1.2f)) { yield return b; } }
        }

        private static List<string> Said()
        {
            Speaker other = SocialLink.IsHost ? Speaker.Guest : Speaker.Host;
            return SocialLink.Chat.Lines.Where(l => l.Who == other).Select(l => l.Text).ToList();
        }

        private static bool Heard(string what) { return Said().Contains(what); }

        // ---- hands ----

        private static T PartOf<T>(World w) where T : UnityEngine.Object
        {
            return UnityEngine.Object.FindObjectsOfType<T>().FirstOrDefault(x => ReferenceEquals(Traverse.Create(x).Property("World").GetValue(), w));
        }

        /// <summary>The End turn button: a left click (every soldier has to be done first), or the right click that insists.</summary>
        private static void EndTurnButton(World w, bool insist)
        {
            Do("end turn button", () => AccessTools.Method(typeof(GCTurnControlFragment), "HandleEndTurn").Invoke(PartOf<GCTurnControlFragment>(w), new object[] { insist }));
        }

        private static void Yes(DialogSystem box)
        {
            Do("yes", () =>
            {
                var open = (System.Collections.IList)AccessTools.Field(typeof(DialogSystem), "_controllerStack").GetValue(box);
                ((IDialogBoxResolver)open[open.Count - 1]).Resolve(DialogSystem.ACCEPT);
            });
        }

        private static string Where(Address a) { return a.floor + " " + a.i + " " + a.j; }

        private static bool SeenBy(Entity player, Address at) { return player.FogOfWar().GetValue(at) && player.FieldOfViewAccumulator().GetValue(at); }

        private static bool Marked(Entity e) { return e.HasTurnStatus() && e.TurnStatus().value == TurnStatusComponent.Type.Finished; }

        // ---- "bvote", host ----

        private static int _ends;   // turns the game really ended
        private static int _dark;   // questions about dark tiles answered

        private static void CountEnds(bool __result)
        {
            if (__result) { Tell("the game ended the player's turn, n=" + ++_ends); }
        }

        /// <summary>What the host does all the time: keeps the guest's soldiers in time units and says what stands on a dark tile.</summary>
        private static void Serve(World w, List<Entity> his)
        {
            foreach (Entity e in his) { if (e.IsCombatantConsciousOnBoard() && e.IsAnimationIdle() && e.TimeUnits().Value < 25f) { e.DeltaTimeUnits(100f); } }
            List<string> asked = Said().Where(x => x.StartsWith("dark ", StringComparison.Ordinal)).ToList();
            if (asked.Count <= _dark) { return; }
            string[] p = asked[_dark].Split(' ');
            Board board = w.GetSystem<BoardSystem>().Board;
            var at = new Address(int.Parse(p[1], CultureInfo.InvariantCulture), int.Parse(p[2], CultureInfo.InvariantCulture), int.Parse(p[3], CultureInfo.InvariantCulture), board.BoardParam);
            string answer = (SeenBy(BattleOrders.Player(w), at) ? "seen " : "unseen ") + (board.IsAnySet(at, Pathing.BlockingIfNotCrushable) ? "blocked " : "free ") + Where(at);
            if (SocialLink.Say(answer)) { _dark++; Tell("the guest asks about a tile: " + answer); }
        }

        private static IEnumerable<bool> HostVotes()
        {
            World w = BattleOrders.BattleWorld();
            foreach (bool b in Till(() => BattleOrders.View != null && PartOf<GCTurnControlFragment>(w) != null, 15f)) { yield return b; }
            Entity me = BattleOrders.Player(w);
            List<Entity> men = me.Controlling().Where(e => e.IsCombatantConsciousOnBoard()).ToList(), his = men.Where(BattleOrders.GuestCommands).ToList();
            Judge("the host and the guest to have soldiers each", his.Count > 0 && his.Count < men.Count, his.Count + " of " + men.Count + " are the guest's");
            foreach (Entity e in men) { e.AddHitPoints(0f, 400f, 400f); }
            // A short alien turn: three of them are left, far away and too tough for the mission to end by chance.
            List<Entity> aliens = w.GetPlayer(XenonautsConstants.Players.ALIEN).Controlling().Where(e => e.IsCombatantConsciousOnBoard())
                .OrderByDescending(e => men.Min(m => (m.Address().value.position - e.Address().value.position).sqrMagnitude)).ToList();
            foreach (Entity e in aliens.Take(3)) { e.AddHitPoints(0f, 400f, 400f); }
            foreach (Entity e in aliens.Skip(3)) { e.HitPointsToMinimum(); foreach (bool b in Till(() => false, 0.3f)) { yield return b; } }
            var acts = w.GetSystem<ActionSystem>();
            foreach (bool b in Till(() => !acts.IsBusy && acts.IsEmpty, 12f)) { yield return b; }
            new Harmony("x2coop.probe.votes").Patch(AccessTools.Method(typeof(GroundCombatUIStateSystem), "TryEndTurn"), postfix: new HarmonyMethod(typeof(BattleClickScript), nameof(CountEnds)));
            int round = BattleOrders.Round(w);
            Tell("round " + round + ", " + aliens.Count + " aliens, the guest may begin");
            foreach (bool b in Say("begin")) { yield return b; }

            // ---- the guest votes and takes it back ----
            foreach (bool b in Till(() => { Serve(w, his); return Heard("end your turn"); }, 100f)) { yield return b; }
            Judge("the turn to be open after every vote the guest took back", Heard("end your turn") && _ends == 0 && BattleOrders.PlayersTurn(w) && BattleOrders.Round(w) == round,
                "guest " + (Heard("end your turn") ? "is through" : "is silent") + ", turns ended " + _ends + ", round " + round + " -> " + BattleOrders.Round(w));

            // ---- the host votes with the left click, which marks every soldier who has moved as done ----
            int clicks = 0;
            Func<bool> ready = () => BattleOrders.View != null && BattleOrders.View.HostReady;
            while (!ready() && _ends == 0 && clicks < men.Count + 3 && Time.realtimeSinceStartup < _until)
            {
                clicks++;
                EndTurnButton(w, false);
                foreach (bool b in Till(ready, 0.4f)) { yield return b; }
            }
            Judge("the host's End turn to wait for the guest", ready() && _ends == 0 && BattleOrders.PlayersTurn(w), clicks + " clicks, host ready=" + ready() + ", turns ended " + _ends);
            int marked = his.Count(Marked);
            Judge("the host's click to have marked soldiers of the guest as done on this PC (else the next check on the guest proves nothing)", marked > 0, marked + " of " + his.Count + " marked");
            foreach (bool b in Say("the host waits")) { yield return b; }
            foreach (bool b in Till(() => { Serve(w, his); return Heard("click once more"); }, 45f)) { yield return b; }
            EndTurnButton(w, true);
            foreach (bool b in Till(() => _ends > 0, 1.5f)) { yield return b; }
            Judge("a second click on the host to leave its vote as it is", Heard("click once more") && ready() && _ends == 0, "host ready=" + ready() + ", turns ended " + _ends);
            foreach (bool b in Say("clicked")) { yield return b; }

            // ---- both votes ----
            foreach (bool b in Till(() => _ends > 0, 25f)) { yield return b; }
            foreach (bool b in Till(() => _ends > 0 && BattleOrders.Round(w) > round && BattleOrders.PlayersTurn(w), 110f)) { yield return b; }
            foreach (bool b in Till(() => false, 3f)) { yield return b; }
            Judge("both votes together to end the turn once", _ends == 1 && BattleOrders.Round(w) == round + 1 && BattleOrders.PlayersTurn(w) && !ready(),
                "turns ended " + _ends + ", round " + round + " -> " + BattleOrders.Round(w) + ", players turn=" + BattleOrders.PlayersTurn(w) + ", host ready=" + ready());

            // ---- the guest's soldiers fall ----
            foreach (Entity e in his.Where(e => e.IsCombatantConsciousOnBoard()).ToList()) { e.HitPointsToMinimum(); foreach (bool b in Till(() => false, 0.3f)) { yield return b; } }
            foreach (bool b in Till(() => !his.Any(e => e.IsAlive() && e.IsCombatantConsciousOnBoard()) && !acts.IsBusy && acts.IsEmpty, 12f)) { yield return b; }
            Judge("the guest's soldiers to have fallen and the host's to stand", !his.Any(e => e.IsAlive() && e.IsCombatantConsciousOnBoard()) && men.Except(his).Any(e => e.IsCombatantConsciousOnBoard()),
                his.Count(e => e.IsAlive() && e.IsCombatantConsciousOnBoard()) + " of the guest's stand, " + men.Except(his).Count(e => e.IsCombatantConsciousOnBoard()) + " of the host's");
            foreach (bool b in Say("they have fallen")) { yield return b; }
            foreach (bool b in Till(() => Heard("read"), 25f)) { yield return b; }
            for (int n = 0; n < 12 && _ends < 2; n++) { EndTurnButton(w, true); foreach (bool b in Till(() => _ends > 1, 0.5f)) { yield return b; } }
            Judge("the host alone to end the turn once the guest has nobody left", _ends == 2, "turns ended " + _ends);
        }

        // ---- "bvote", guest ----

        private static bool Voted { get { return S != null && S.GuestReady; } }

        private static string State() { return S == null ? "no list" : "round " + S.Round + ", players turn=" + S.PlayersTurn + ", guest ready=" + S.GuestReady + ", host ready=" + S.HostReady; }

        private static IEnumerable<bool> Vote()
        {
            if (!Voted) { EndTurnButton(W, true); } // on a vote that stands, the click would take it back
            foreach (bool b in Till(() => Voted, 6f)) { yield return b; }
            foreach (bool b in Till(() => false, 0.4f)) { yield return b; }
        }

        private static IEnumerable<bool> Answered()
        {
            foreach (bool b in Till(() => !BattleRequests.Waiting && BattleClicks.Queued == 0, 25f)) { yield return b; }
        }

        /// <summary>A vote, then this click: the order is carried out and the vote is gone.</summary>
        private static IEnumerable<bool> OrderAfterVote(string what, Func<string> click)
        {
            foreach (bool b in Vote()) { yield return b; }
            bool voted = Voted;
            int round = S.Round;
            BattleRequestsMark();
            string pressed = click();
            yield return true;
            bool asked = Asked();
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => !Voted, 3f)) { yield return b; }
            Judge("the vote to be taken back by " + what, voted && asked && Code() == BattleCode.Done && !Voted && S.Round == round && S.PlayersTurn,
                "voted=" + voted + ", " + pressed + (asked ? ", asked, " : ", no order, ") + Code() + ", then " + State());
        }

        private static string Overwatch(Entity gun)
        {
            bool on = !gun.OverwatchReaction().value;
            foreach (GCItemFragment f in UnityEngine.Object.FindObjectsOfType<GCItemFragment>())
            {
                if (!Asked() && ReferenceEquals(Traverse.Create(f).Property("World").GetValue(), W) && Shows(f, gun)) { Do("overwatch button", () => f.OnOverwatchToggleChanged(on)); }
            }
            return "overwatch " + (on ? "on" : "off");
        }

        private static IEnumerable<bool> GuestVotes()
        {
            foreach (bool b in Till(() => BattleClicks.Commanding && S != null && S.PlayersTurn && Ui() == "PlayerControl" && Heard("begin"), 250f)) { yield return b; }
            _until = Time.realtimeSinceStartup + 175f;
            List<int> mine = S == null ? new List<int>() : S.Soldiers.Where(s => s.Yours && s.Able).Select(s => s.Key).ToList();
            Judge("the guest to command soldiers in the battle", mine.Count > 0 && Heard("begin"), mine.Count + " soldiers, watching=" + BattleMirror.Watching + ", " + State());
            if (mine.Count == 0) { yield break; }
            int round = S.Round;
            Func<int, Entity> watcher = k => Me(k).Items.Select(i => BattleClicks.Local(W, i.Id)).FirstOrDefault(i => i != null && i.HasOverwatchReaction());
            int who = mine.FirstOrDefault(k => watcher(k) != null);
            if (who == 0) { who = mine[0]; }
            foreach (bool b in Take(who)) { yield return b; }

            // ---- votes ----
            EndTurnButton(W, true);
            foreach (bool b in Vote()) { yield return b; } // the second click comes before the host's list does
            foreach (bool b in Till(() => false, 1f)) { yield return b; }
            Judge("two quick clicks on End turn to be one vote", Voted && S.Round == round, State());
            EndTurnButton(W, true);
            foreach (bool b in Till(() => !Voted, 5f)) { yield return b; }

            Entity gun = watcher(who);
            if (gun == null) { Judge("the vote to be taken back by overwatch", false, "no soldier with a weapon for it"); }
            else { foreach (bool b in OrderAfterVote("overwatch, which is over at once", () => Overwatch(gun))) { yield return b; } }
            foreach (bool b in OrderAfterVote("crouching", () => Press(p => p is CrouchActParameters))) { yield return b; }
            foreach (bool b in IntoTheDark(who)) { yield return b; }
            foreach (bool b in DoneButton(who, mine)) { yield return b; }

            // ---- the host votes first ----
            // "Done" is this player's own mark. A new round wipes it; here the same round goes on.
            foreach (int k in mine) { if (Body(k) != null) { Body(k).AddTurnStatus(TurnStatusComponent.Type.Unused); } }
            foreach (bool b in Say("end your turn")) { yield return b; }
            foreach (bool b in Till(() => Heard("the host waits") && S.HostReady, 45f)) { yield return b; }
            foreach (bool b in Till(() => false, 2f)) { yield return b; }
            bool waits = S.HostReady;
            List<int> able = mine.Where(k => Me(k).Able).ToList();
            List<string> grey = able.Where(k => Marked(Body(k))).Select(k => Name(Body(k))).ToList();
            Judge("none of the guest's soldiers to be marked as done by the host's End turn", waits && grey.Count == 0, "host ready=" + waits + ", marked: " + (grey.Count == 0 ? "nobody" : string.Join(", ", grey.ToArray())));
            var visited = new HashSet<Entity>();
            for (int n = 0; n < able.Count; n++)
            {
                Optional<Entity> next = CombatantTurnStatusSystem.CycleToNextUnfinishedTurnCombatant(Player(), Selected(), 0, 0);
                if (next.IsSet) { visited.Add(next.Value); }
                yield return true;
            }
            Judge("Tab to reach every soldier of the guest while the host waits", waits && visited.Count == able.Count && visited.All(Mine), visited.Count + " of " + able.Count);
            int other = able.FirstOrDefault(k => !Equals(Body(k), Selected()));
            if (other == 0) { other = who; }
            Pick(GCPickingReport.Context.Select, Body(other), Body(other).Address().value, false);
            foreach (bool b in Till(() => false, 0.6f)) { yield return b; }
            Judge("a click to select a soldier while the host waits", waits && Equals(Selected(), Body(other)), Name(Selected()) + ", told: " + BattleClicks.Line);
            foreach (bool b in Till(() => (BattleClicks.Line ?? string.Empty).Contains("The host is waiting for you."), 5f)) { yield return b; }
            Judge("the guest to read that the host waits", waits && (BattleClicks.Line ?? string.Empty).Contains("The host is waiting for you."), BattleClicks.Line);
            bool low = Me(other).Crouched;
            BattleRequestsMark();
            string pressed = Press(p => p is CrouchActParameters);
            yield return true;
            bool asked = Asked();
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => Me(other).Crouched != low, 3f)) { yield return b; }
            foreach (bool b in Till(() => false, 1f)) { yield return b; }
            Judge("an order to be carried out while the host waits, and the turn to stay open", asked && Code() == BattleCode.Done && Me(other).Crouched != low && S.PlayersTurn && S.Round == round && S.HostReady && !S.GuestReady,
                pressed + (asked ? ", asked, " : ", no order, ") + Code() + ", " + State());
            foreach (bool b in Say("click once more")) { yield return b; }
            foreach (bool b in Till(() => Heard("clicked"), 12f)) { yield return b; }
            Judge("the turn to be open after the host's second click", Heard("clicked") && S.HostReady && S.PlayersTurn && S.Round == round, State());

            // ---- both votes ----
            EndTurnButton(W, true);
            foreach (bool b in Till(() => S != null && S.Round > round && S.PlayersTurn, 130f)) { yield return b; }
            foreach (bool b in Till(() => false, 2f)) { yield return b; }
            Judge("the next round, one further, with both votes cleared", S != null && S.Round == round + 1 && S.PlayersTurn && !S.HostReady && !S.GuestReady, "from round " + round + " to " + State());

            // ---- nobody left ----
            foreach (bool b in Till(() => Heard("they have fallen") && S != null && !S.Soldiers.Any(s => s.Yours && s.Able), 45f)) { yield return b; }
            foreach (bool b in Till(() => false, 5f)) { yield return b; } // a note about an order stands for four seconds
            bool any = S != null && S.Soldiers.Any(s => s.Yours), fell = S != null && !S.Soldiers.Any(s => s.Yours && s.Able);
            string line = BattleClicks.Line ?? "nothing", should = any ? "None of your soldiers can act. The host ends the turn." : "You command no soldier right now. The host can give you one.";
            Judge("the guest whose soldiers have fallen to read \"" + should + "\"", Heard("they have fallen") && fell && line == should, "\"" + line + "\", " + State());
            Judge("not a word about a soldier the host has not given", fell && line.IndexOf("not given", StringComparison.OrdinalIgnoreCase) < 0, "\"" + line + "\"");
            foreach (bool b in Say("read")) { yield return b; }
        }

        /// <summary>The "Done" button on every soldier, the game's question after the last, and "Done" once more.</summary>
        private static IEnumerable<bool> DoneButton(int who, List<int> mine)
        {
            DialogSystem box = W.GetSystem<DialogSystem>();
            Action done = () => Do("done button", () => PartOf<GCTurnControlFragment>(W).MarkSoldierAsDoneAndMoveOn());
            int presses = 0;
            while (!box.Active && presses < mine.Count + 2)
            {
                presses++;
                done();
                foreach (bool b in Till(() => box.Active, 0.6f)) { yield return b; }
            }
            bool asks = box.Active, early = Voted;
            if (asks) { Yes(box); }
            foreach (bool b in Till(() => Voted, 6f)) { yield return b; }
            Judge("\"Done\" on the last soldier to ask, and yes to be the vote", asks && !early && Voted, presses + " presses, question=" + asks + ", " + State());
            foreach (bool b in Till(() => !box.Active, 5f)) { yield return b; }
            foreach (bool b in Till(() => (BattleClicks.Line ?? string.Empty).Contains("You ended your turn."), 5f)) { yield return b; }
            string says = BattleClicks.Line ?? "nothing";
            done();
            foreach (bool b in Till(() => box.Active, 1.5f)) { yield return b; }
            bool again = box.Active;
            if (again) { Yes(box); }
            foreach (bool b in Till(() => !Voted, 2f)) { yield return b; }
            Judge("\"Done\" once more to leave the vote as it is", asks && Voted && !again, "question=" + again + ", " + State());

            // Crouch for one who crouches: refused, so nothing has changed and the vote stands.
            foreach (bool b in Take(who)) { yield return b; }
            Do("an order for nothing", () => W.HandleEvent(new CrouchActParameters(Body(who), Me(who).Crouched).CreateActCommand(true, false)));
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => !Voted, 1.5f)) { yield return b; }
            Judge("an order the host refuses to leave the vote as it is", Code() == BattleCode.AlreadySo && Voted, Code() + ", " + State());

            EndTurnButton(W, true);
            foreach (bool b in Till(() => !Voted, 5f)) { yield return b; }
            Judge("End turn pressed again to do what the line says: keep playing", says.Contains("Press End turn again to keep playing.") && !Voted, "\"" + says + "\", then " + State());
        }

        /// <summary>
        /// A vote, then two clicks on a tile that is blocked and that nobody sees. The host is asked before the order
        /// goes out whether that is so in its own battle too.
        /// </summary>
        private static IEnumerable<bool> IntoTheDark(int who)
        {
            foreach (bool b in Vote()) { yield return b; }
            bool voted = Voted;
            foreach (bool b in Take(who)) { yield return b; }
            Board board = W.GetSystem<BoardSystem>().Board;
            Address from = Body(who).Address().value;
            Entity me = Player();
            var dark = new List<Address>();
            for (int i = -40; i <= 40; i++)
            {
                for (int j = -40; j <= 40; j++)
                {
                    if (i * i + j * j < 9 || !Address.ComputeValidity(from.floor, from.i + i * 2, from.j + j * 2, board.BoardParam)) { continue; }
                    var at = new Address(from.floor, from.i + i * 2, from.j + j * 2, board.BoardParam);
                    if (at.isValid && at.addressType == AddressType.Centre && board.IsAnySet(at, Pathing.BlockingIfNotCrushable) && !SeenBy(me, at)) { dark.Add(at); }
                }
            }
            Func<Address, float> far = a => (a.position - Body(who).Address().value.position).magnitude;
            dark = dark.OrderBy(far).ToList();
            string tried = dark.Count + " such tiles; ";
            BattleSoldier before = Me(who), after = before;
            Address goal = Address.EMPTY;
            var told = new List<string>();
            float was = 0f, left = 0f;
            int orders = 0, asks = 0;
            float stop = Mathf.Min(_until, Time.realtimeSinceStartup + 40f);
            var refusals = new HashSet<string>(Enum.GetValues(typeof(BattleCode)).Cast<BattleCode>().Where(c => c != BattleCode.Done && c != BattleCode.Stopped && c != BattleCode.None).Select(BattleRequests.Say));
            foreach (Address at in dark)
            {
                if (orders == 3 || asks == 6 || Time.realtimeSinceStartup > stop) { break; }
                Path(at, KeyCode.Mouse0);
                yield return true;
                var way = PartOf<MovementControlFragment>(W).Path;
                if (way == null || way.Count < 2 || way.Nodes.Last().Address != at) { continue; }
                asks++;
                foreach (bool b in Say("dark " + Where(at))) { yield return b; }
                foreach (bool b in Till(() => Said().Any(x => x.EndsWith("ed " + Where(at), StringComparison.Ordinal) || x.EndsWith("free " + Where(at), StringComparison.Ordinal)), 6f)) { yield return b; }
                if (!Heard("unseen blocked " + Where(at))) { tried += Where(at) + " is not so on the host; "; continue; }
                foreach (bool b in Till(() => !refusals.Contains(BattleClicks.Line ?? string.Empty), 5f)) { yield return b; } // of the order before this one
                before = Me(who);
                was = far(at);
                goal = at;
                BattleRequestsMark();
                for (int n = 0; n < 3 && !Asked(); n++) { Path(at, KeyCode.Mouse0); yield return true; }
                if (!Asked()) { tried += Where(at) + " no order; "; continue; }
                orders++;
                told.Clear();
                Func<bool> read = () => { string s = BattleClicks.Line; if (s != null && !told.Contains(s)) { told.Add(s); } return !BattleRequests.Waiting && BattleClicks.Queued == 0; };
                foreach (bool b in Till(read, 45f)) { yield return b; }
                foreach (bool b in Till(() => { read(); return false; }, 1.5f)) { yield return b; }
                after = Me(who);
                left = far(at);
                tried += Where(at) + " " + Code() + "; ";
                // A new enemy in sight before the first step stops any walk, to a free tile as well: the next tile, then.
                if (Code() != BattleCode.GameRefused || after.I != before.I || after.J != before.J) { break; }
            }
            List<string> bad = told.Where(refusals.Contains).ToList();
            string saw = tried + "goal " + (orders == 0 ? "none" : Where(goal)) + ", " + Show(before) + " -> " + Show(after) + ", tiles to go " + (was / 2f).ToString("0.0", CultureInfo.InvariantCulture) + " -> " + (left / 2f).ToString("0.0", CultureInfo.InvariantCulture);
            Judge("a walk to a blocked tile nobody sees to start and stop on the way", orders > 0 && Code() == BattleCode.Stopped && left < was && left > 0f, saw);
            Judge("no refusal to give away what stands there", orders > 0 && bad.Count == 0, "told: " + string.Join(" / ", told.ToArray()));
            foreach (bool b in Till(() => !Voted, 3f)) { yield return b; }
            Judge("the vote to be taken back by a walk", voted && orders > 0 && !Voted, "voted=" + voted + ", " + State());
        }

        // ---- "bmind", host ----

        private static readonly string Mind = GroundCombatConstants.NAME_ABILITY_MIND_CONTROL;

        private static IEnumerable<bool> HostMind()
        {
            World w = BattleOrders.BattleWorld();
            Entity me = BattleOrders.Player(w), them = w.GetPlayer(XenonautsConstants.Players.ALIEN);
            List<Entity> all = me.Controlling().Where(e => e.IsCombatantConsciousOnBoard()).OrderBy(e => e.ID).ToList();
            Entity soldier = all.Last(e => e.GCCombatantMeta().CanBeHealed()), alien = them.Controlling().First(e => e.IsCombatantConsciousOnBoard());
            foreach (Entity e in all) { e.AddHitPoints(0f, 400f, 400f); } // the soldier under control may shoot at one who drives by
            alien.AddHitPoints(0f, 400f, 400f);

            // As on an alien with psionics: the attack it casts, and the control that follows a success.
            var skills = alien.HasGCAbilityDefinitions() ? alien.GCAbilityDefinitions().value.ToList() : new List<GCAbilityDefinition>();
            skills.Add(new MindControlAttackAbilityDefinition());
            skills.Add(new MindControlAbilityDefinition());
            if (alien.HasGCAbilityDefinitions()) { alien.RemoveGCAbilityDefinitions(); } // so that the new list counts as added
            alien.AddGCAbilityDefinitions(skills);
            yield return true;
            bool has = alien.HasAbilities() && alien.Abilities().HasAbility(Mind);
            Judge("an alien with the ability", has, "alien " + alien.ID + ": " + (alien.HasAbilities() ? string.Join(", ", alien.Abilities().Keys.ToArray()) : "no abilities"));
            if (!has) { yield break; }

            // What MindControlAttackAbility queues when the attack succeeds.
            w.QueueEvent(new AbilityEvent(Mind, alien, soldier, new RoundCommand { Round = BattleOrders.Round(w) }, null));
            var acts = w.GetSystem<ActionSystem>();
            Func<bool> held = () => Equals(soldier.Controller()?.Value, them) && w.GetSystem<AbilitySystem>().GetAbilityActiveOnTarget(Mind, soldier).IsSet;
            foreach (bool b in Till(() => held() && !acts.IsBusy && acts.IsEmpty, 45f)) { yield return b; }
            foreach (bool b in Till(() => BattleWatch.Ready(w), 20f)) { yield return b; }
            Judge("a soldier under alien control, in a battle that can be saved", held() && BattleWatch.Ready(w),
                "soldier " + soldier.ID + " controlled by " + Name(soldier.Controller()?.Value) + ", running " + w.GetSystem<AbilitySystem>().GetActiveAbilities().Count(a => a.Ability.Definition.ID == Mind));
            Log.Info(Minds + ": ready for the guest");

            foreach (bool b in Till(() => BattleWatch.Blind || (SocialLink.Peer >= 0 && BattleOrders.View != null && Heard("in the battle")), 170f)) { yield return b; }
            Judge("the guest to join this battle and see it", SocialLink.Peer >= 0 && !BattleWatch.Blind && Heard("in the battle"),
                "guest " + (SocialLink.Peer >= 0 ? "connected" : "not connected") + ", refused the battle=" + BattleWatch.Blind + ", list=" + (BattleOrders.View != null));
            foreach (bool b in Say(BattleWatch.Blind ? "no battle" : "held " + soldier.ID)) { yield return b; }
            foreach (bool b in Till(() => SocialLink.Peer < 0 || Heard("guest is through"), BattleWatch.Blind ? 10f : 75f)) { yield return b; }
            Judge("the guest to play to its end line", Heard("guest is through"), "guest " + (SocialLink.Peer >= 0 ? "connected" : "gone"));
            Judge("the soldier to be under alien control still", held(), "controlled by " + Name(soldier.Controller()?.Value));
        }

        // ---- "bmind", guest ----

        private static IEnumerable<bool> GuestMind()
        {
            foreach (bool b in Till(() => BattleMirror.Watching || Heard("no battle"), 120f)) { yield return b; } // the host hears it when the save is refused
            Judge("the battle's save to be accepted", BattleMirror.Watching, "watching=" + BattleMirror.Watching + ", session " + SessionClient.Status + ", mirror " + MirrorState.Mode);
            if (!BattleMirror.Watching) { yield break; }
            foreach (bool b in Till(() => BattleClicks.Commanding && S != null && S.PlayersTurn && Ui() == "PlayerControl", 40f)) { yield return b; }
            List<AbilityState> running = W.GetSystem<AbilitySystem>().GetActiveAbilities().Where(a => a.Ability.Definition.ID == Mind).ToList();
            Entity soldier = running.Count == 1 ? running[0].Target : null, alien = running.Count == 1 ? running[0].Source : null;
            Judge("the running mind control to be in the guest's copy", soldier != null && alien != null, running.Count + " running, soldier " + Name(soldier) + ", alien " + Name(alien));
            Judge("the alien in the copy to have the ability", alien != null && alien.HasAbilities() && alien.Abilities().HasAbility(Mind), alien == null ? "no alien" : alien.HasAbilities() ? string.Join(", ", alien.Abilities().Keys.ToArray()) : "no abilities");
            Entity them = W.GetPlayer(XenonautsConstants.Players.ALIEN);
            Judge("the aliens to control him on the guest too, and the soldiers' side to own him", soldier != null && Equals(soldier.Controller()?.Value, them) && Equals(soldier.Owner()?.Value, Player()),
                soldier == null ? "nobody" : "controlled by " + Name(soldier.Controller()?.Value) + ", owned by " + Name(soldier.Owner()?.Value));
            foreach (bool b in Say("in the battle")) { yield return b; }
            foreach (bool b in Till(() => Said().Any(x => x.StartsWith("held ", StringComparison.Ordinal)), 15f)) { yield return b; }
            Replication.EntityIdMap map = Replication.StateApplier.Map;
            int id = soldier == null || map == null ? -1 : map.HostIdLive(soldier.ID);
            Judge("both PCs to mean the same soldier", id > 0 && Heard("held " + id), "guest " + id + ", host said: " + (Said().LastOrDefault(x => x.StartsWith("held ", StringComparison.Ordinal)) ?? "nothing"));
            Judge("him not to be on the list of soldiers to command", id > 0 && S != null && S.Soldiers.Length > 0 && S.Soldiers.All(s => s.Id != id), (S == null ? 0 : S.Soldiers.Length) + " on the list");

            // ---- what a friend who came late does first: he clicks a soldier and gives an order ----
            _until = Mathf.Min(_until, Time.realtimeSinceStartup + 60f); // the host waits 75 s for the end
            foreach (bool b in Till(() => Mine(Selected()), 3f)) { yield return b; }
            Judge("one of the guest's own to be selected from the start", Mine(Selected()), Name(Selected()));
            // The guest has the last half of the squad. With a soldier under alien control that half begins with a vehicle.
            // It cannot crouch, so the game shows no button for that when it is selected: a soldier has to be picked for it.
            List<int> mine = S == null ? new List<int>() : S.Soldiers.Where(s => s.Yours && s.Able && s.Time > 12 && Body(s.Key) != null).Select(s => s.Key).ToList();
            int who = mine.FirstOrDefault(k => Body(k).GCCombatantMeta().CanCrouch()), wheels = mine.FirstOrDefault(k => !Body(k).GCCombatantMeta().CanCrouch());
            if (who == 0) { Judge("a soldier of the guest to take an order", false, "nobody among " + mine.Count + " can crouch, line: " + BattleClicks.Line); }
            else { foreach (bool b in ClickAndCrouch(who, mine.FirstOrDefault(k => k != who))) { yield return b; } }
            if (wheels == 0) { Judge("a vehicle of the guest to take an order", false, "none among " + mine.Count + ", line: " + BattleClicks.Line); }
            else { foreach (bool b in ClickAndDrive(wheels, mine.FirstOrDefault(k => k != wheels))) { yield return b; } }
        }

        private static GCOperationButtonController CrouchButton(Entity body)
        {
            return UnityEngine.Object.FindObjectsOfType<GCOperationButtonController>().FirstOrDefault(b => b.Target != null
                && b.Target.Parameters is CrouchActParameters && Equals(((CrouchActParameters)b.Target.Parameters).Actor, body));
        }

        /// <summary>A click on the unit where it stands, as a player selects it. Another one is selected before, or the click would prove nothing.</summary>
        private static IEnumerable<bool> ClickOn(int key, int another, string what)
        {
            Entity body = Body(key);
            if (Equals(Selected(), body) && another != 0) { foreach (bool b in Take(another)) { yield return b; } }
            bool other = Selected() != null && !Equals(Selected(), body);
            Pick(GCPickingReport.Context.Select, body, body.Address().value, false);
            foreach (bool b in Till(() => Equals(Selected(), body), 2f)) { yield return b; }
            foreach (bool b in Till(() => false, 0.6f)) { yield return b; }
            Judge("a click to select " + what, other && Equals(Selected(), body), "another before=" + other + ", now " + Name(Selected()) + (Equals(Selected(), body) ? " (the one clicked)" : string.Empty)
                + ", " + Aim(body) + ", screen " + Ui() + ", told: " + BattleClicks.Line);
        }

        private static IEnumerable<bool> ClickAndCrouch(int who, int another)
        {
            foreach (bool b in ClickOn(who, another, "a soldier of the guest")) { yield return b; }
            Entity body = Body(who);
            bool low = Me(who).Crouched;
            foreach (bool b in Till(() => CrouchButton(body) != null, 3f)) { yield return b; }
            BattleRequestsMark();
            string pressed = Press(p => p is CrouchActParameters && Equals(((CrouchActParameters)p).Actor, body));
            yield return true;
            bool asked = Asked();
            foreach (bool b in Answered()) { yield return b; }
            foreach (bool b in Till(() => Me(who).Crouched != low && CrouchAct.IsCrouching(body) != low, 5f)) { yield return b; }
            Judge("a soldier of the guest to take an order", asked && Code() == BattleCode.Done && Me(who).Crouched != low && CrouchAct.IsCrouching(body) != low,
                pressed + (asked ? ", asked, " : ", no order, ") + Code() + ": " + Show(Me(who)) + ", crouched in the guest's copy=" + CrouchAct.IsCrouching(body) + ", screen " + Ui());
        }

        /// <summary>Clicks on tiles around it until it has left its own. A new enemy in sight may stop it on the way, as in the game.</summary>
        private static IEnumerable<bool> ClickAndDrive(int who, int another)
        {
            foreach (bool b in ClickOn(who, another, "a vehicle of the guest")) { yield return b; }
            Entity body = Body(who);
            bool crouches = CrouchButton(body) != null;
            BattleSoldier before = Me(who);
            Func<bool> left = () => Me(who).Key != 0 && (Me(who).I != before.I || Me(who).J != before.J);
            string tried = string.Empty;
            float stop = Time.realtimeSinceStartup + 25f;
            foreach (int far in new[] { 2, 3, 1 })
            {
                foreach (Address way in BattleOrders.Around)
                {
                    if (left() || Time.realtimeSinceStartup > stop) { break; }
                    Address to = Tile(before, way, far);
                    if (!to.isValid) { continue; }
                    BattleRequestsMark();
                    for (int n = 0; n < 3 && !Asked(); n++) { Path(to, KeyCode.Mouse0); yield return true; } // the first click shows the way
                    if (!Asked()) { tried += Where(to) + " no order; "; continue; }
                    foreach (bool b in Answered()) { yield return b; }
                    foreach (bool b in Till(left, 2f)) { yield return b; }
                    tried += Where(to) + " " + Code() + "; ";
                }
            }
            Func<bool> same = () => body.HasAddress() && body.Address().value.floor == Me(who).Floor && body.Address().value.i == Me(who).I && body.Address().value.j == Me(who).J;
            foreach (bool b in Till(() => left() && same(), 5f)) { yield return b; }
            Judge("a vehicle of the guest to take an order", left() && same() && (Code() == BattleCode.Done || Code() == BattleCode.Stopped) && Me(who).Time < before.Time,
                tried + Show(before) + " -> " + Show(Me(who)) + ", in the guest's copy at " + (body.HasAddress() ? Where(body.Address().value) : "none") + ", crouch button=" + crouches);
        }
    }
}
#endif
