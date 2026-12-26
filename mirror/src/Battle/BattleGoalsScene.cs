#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Boards.System;
using Common.Mechanics.Factions;
using Common.UI.Toasts;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Social;
using Xenonauts;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Systems.Objectives;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.Utils;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only: the mission goals and the notices of the host on the guest's battle screen (BattleGoals).
    ///   -x2coop.battleGoals=1   the guest is there from the start
    ///   -x2coop.battleGoals=2   the host's goals change before a guest is there, who joins during the battle
    ///                           (host also -x2coop.battleProbeAlone=1; start the guest at "bgoals: ready for the guest")
    /// Both on both PCs, with -x2coop.battleProbe=default_rifles -x2coop.battleProbeNet=1. One line per check, "bgoals: ok ..." or
    /// "bgoals: WRONG expected ..., got ...", and each PC ends with "bgoals: end ok=n wrong=n". A host that is started with
    /// -x2coop.allowAll=0 also needs -x2coop.battleWatch=1, or the guest stays on the map. Without -x2coop.battleOrders=1 the
    /// guest only watches, and has to read the same.
    ///
    /// What to take out of the mod to see a check fail:
    ///   the guest's goals              SessionClient: the BattleGoals.OnGoals line
    ///   without a tag                  BattleGoals.Words and BattleGoalsMsg.ReadBody: Plain(...), both of them
    ///   the guest's own drawing        BattleGoals.DrawPrefix: "return true;" first
    ///   goals from before the guest    BattleGoals.DrawPostfix: also return when !SessionHost.HasGuest
    ///   somebody panicked, resisted    BattleGoals.NoteClasses: the line of that class
    ///   the host's own click           BattleGoals.Shares: "return true;" first
    /// </summary>
    internal static partial class BattleClickScript
    {
        private const string Goals = "bgoals", Click = "bgoals: only for the host";

        private static int GoalPlan { get { return DebugSettings.GetInt("battleGoals", 0); } }
        internal static bool GoalScene { get { return GoalPlan > 0; } }

        internal static IEnumerable<bool> RunHostGoals() { return Judged(Goals, GoalPlan == 2 ? 290f : 160f, HostGoals()); }

        internal static IEnumerable<bool> RunGuestGoals() { return Judged(Goals, 290f, GuestGoals()); }

        // ---- the screen ----

        private static readonly List<string> _read = new List<string>(); // every notice this PC showed

        private static void NoteShown(ToastSystem __instance, ShowToastCommand __0)
        {
            _read.Add(__0.Message ?? string.Empty);
            Tell("on the screen: " + __0.Message);
        }

        private static void ListenForNotes()
        {
            new Harmony("x2coop.probe.goals").Patch(AccessTools.Method(typeof(ToastSystem), "StartToast"), postfix: new HarmonyMethod(typeof(BattleClickScript), nameof(NoteShown)));
        }

        /// <summary>The lines of the goals panel as the player sees them, or null. "+" reached, "-" failed, "." open.</summary>
        private static List<string> Panel(World w)
        {
            foreach (GCObjectivesFragment f in Resources.FindObjectsOfTypeAll<GCObjectivesFragment>())
            {
                World of = null;
                try { of = f.World; } catch { } // the pattern the game copies its panels from has none
                if (of == null || !ReferenceEquals(of, w)) { continue; }
                return f.ObjectiveContainer.GetComponentsInChildren<GCObjectiveStatusController>(true).Where(c => c.gameObject.activeSelf)
                    .Select(c => (c.Status.sprite == c.OngoingImage ? "." : c.Status.sprite == c.PassedImage ? "+" : "-") + Traverse.Create(c).Field("Text").Property("text").GetValue()).OrderBy(t => t, StringComparer.Ordinal).ToList();
            }
            return null;
        }

        private static string Shown(List<string> lines) { return lines == null ? "no panel" : lines.Count + ": " + string.Join(" | ", lines.ToArray()); }

        /// <summary>Short enough for a chat line, which is how the two PCs compare what they read.</summary>
        private static string Sum(string text)
        {
            uint h = 2166136261;
            foreach (char c in text) { h = unchecked((h ^ c) * 16777619); }
            return h.ToString("x8");
        }

        private static string Sum(List<string> lines) { return lines == null ? "none" : Sum(string.Join("\n", lines.ToArray())); }

        /// <summary>What every goal class of the game does at the end.</summary>
        private static void Draw(World w, params ObjectiveUIUpdateCommand.ObjectiveStatus[] goals)
        {
            var all = new ObjectiveUIUpdateCommand();
            all.Statuses.AddRange(goals);
            Do("draw goals", () => w.HandleEvent(all));
        }

        private static ObjectiveUIUpdateCommand.ObjectiveStatus Goal(Objective.Result state, string text) { return new ObjectiveUIUpdateCommand.ObjectiveStatus(state, text); }

        private static void DrawNew(World w)
        {
            Draw(w, Goal(Objective.Result.Passed, "Goal one (1/3)"), Goal(Objective.Result.Failed, "<size=400%><color=red>Goal two</color></size>"), Goal(Objective.Result.Ongoing, "Goal \\u003Cb>three"));
        }

        private static readonly List<string> New = new List<string> { "+Goal one (1/3)", "-Goal two", ".Goal /u003Cb>three" }.OrderBy(t => t, StringComparer.Ordinal).ToList();

        /// <summary>The mission's goals word themselves anew, as they do when a round begins. Some goal classes ask for the round, some do not.</summary>
        private static string Reword(World w)
        {
            string done = string.Empty, silent = string.Empty;
            Do("reword goals", () =>
            {
                Entity side = BattleOrders.Player(w);
                foreach (Objective o in side.HasObjectives() ? side.Objectives().ToList() : new List<Objective>())
                {
                    var plain = AccessTools.Method(o.GetType(), "UpdateObjectiveText", new Type[0]);
                    var round = AccessTools.Method(o.GetType(), "UpdateObjectiveText", new[] { typeof(int) });
                    if (plain != null) { plain.Invoke(o, null); }
                    else if (round != null) { round.Invoke(o, new object[] { BattleOrders.Round(w) }); }
                    else { silent += o.GetType().Name + " "; continue; }
                    done += o.GetType().Name + " ";
                }
            });
            return (done.Length == 0 ? "nothing " : done) + "wrote" + (silent.Length == 0 ? string.Empty : " (without words: " + silent.Trim() + ")") + ", ";
        }

        // ---- host ----

        private static bool _silent; // the guest let the host wait in vain: from then on only short waits, so that the host's own checks still get their time

        /// <summary>Waits for the guest's answer. The first one that does not come is a finding of its own.</summary>
        private static IEnumerable<bool> Hear(string what, float seconds)
        {
            foreach (bool b in Till(() => Heard(what), _silent ? 1f : seconds)) { yield return b; }
            bool was = _silent;
            _silent = !Heard(what);
            if (_silent && !was) { Judge("the guest to say \"" + what + "\"", false, "nothing in " + (int)seconds + " s, " + Seat()); }
        }

        private static bool GuestSees { get { return SocialLink.Peer >= 0 && BattleWatch.Open && !MirrorState.HostJoinFreeze; } }

        private static string Seat()
        {
            return "guest " + SocialLink.Peer + ", has a copy of the battle=" + GuestSees + ", refused it=" + BattleWatch.Blind
                + ", the host lets it watch=" + BattleSwitches.Watch + " command=" + BattleSwitches.Command;
        }

        private static IEnumerable<bool> HostGoals()
        {
            World w = BattleOrders.BattleWorld();
            ListenForNotes();
            foreach (bool b in Till(() => { List<string> p = Panel(w); return p != null && p.Count > 0; }, 15f)) { yield return b; }
            List<string> own = Panel(w);
            Judge("the host's game to show goals", own != null && own.Count > 0, Shown(own));

            if (GoalPlan == 2)
            {
                DrawNew(w);
                Judge("the host to have new goals before a guest is there", SocialLink.Peer < 0 && Shown(Panel(w)).Contains("Goal one"),
                    (SocialLink.Peer < 0 ? "no guest, " : "a guest who was started before \"ready for the guest\", ") + Shown(Panel(w)));
                Log.Info(Goals + ": ready for the guest");
                foreach (bool b in Till(() => Heard("in the battle"), 220f)) { yield return b; }
                Judge("the guest to join this battle", Heard("in the battle"), Seat());
                _silent = !Heard("in the battle");
            }
            else
            {
                // The battle probe holds this script back until the guest has its copy, if it gets one at all.
                Judge("the guest to see this battle", GuestSees, Seat());
                _silent = !GuestSees;
                foreach (bool b in Say("own " + Sum(own))) { yield return b; }
                foreach (bool b in Hear("own read", 60f)) { yield return b; }
                DrawNew(w);
            }
            foreach (bool b in Say("new goals")) { yield return b; }
            foreach (bool b in Hear("new goals read", 45f)) { yield return b; }

            string who = Reword(w);
            if (Sum(Panel(w)) != Sum(own) && own != null)
            {
                // Not every mission has goals that word themselves: then its first lines are drawn as the game drew them.
                Draw(w, own.Select(t => Goal(t[0] == '+' ? Objective.Result.Passed : t[0] == '-' ? Objective.Result.Failed : Objective.Result.Ongoing, t.Substring(1))).ToArray());
                who += "drawn again, ";
            }
            foreach (bool b in Till(() => Sum(Panel(w)) == Sum(own), 5f)) { yield return b; }
            Judge("the mission's own goals to come back", Sum(Panel(w)) == Sum(own), who + Shown(Panel(w)));
            foreach (bool b in Say("again " + Sum(Panel(w)))) { yield return b; }
            foreach (bool b in Hear("again read", 45f)) { yield return b; }

            // ---- notices ----
            Entity man = BattleOrders.Player(w).Controlling().Where(e => e.IsCombatantConsciousOnBoard() && e.GCCombatantMeta().CanBeHealed())
                .OrderBy(e => BattleOrders.GuestCommands(e) ? 1 : 0).First();
            Entity alien = w.GetPlayer(XenonautsConstants.Players.ALIEN).Controlling().First(e => e.IsCombatantConsciousOnBoard());
            Do("own notice", () => w.QueueEvent(new ShowToastCommand(Click, 2f)));
            foreach (bool b in Till(() => _read.Contains(Click), 5f)) { yield return b; }
            foreach (bool b in Till(() => false, 2f)) { yield return b; }

            Do("resist", () => MindControlAttackAbility.DoMindControlFailedAction(man, alien, new MindControlAbility.DoOnce(() => { })));
            foreach (bool b in Notice(1, "that a soldier resisted", GroundCombatTranslation.MESSAGE_UNIT_RESISTED_MIND_CONTROL, man)) { yield return b; }

            var acts = w.GetSystem<ActionSystem>();
            foreach (bool b in Till(() => !acts.IsBusy && acts.IsEmpty, 10f)) { yield return b; }
            Do("panic", () => w.HandleEvent(new PanicAct.Parameters(man).CreateActCommand(false)));
            foreach (bool b in Notice(2, "that a soldier panicked", GroundCombatTranslation.MESSAGE_UNIT_PANICKED, man)) { yield return b; }

            foreach (bool b in Till(() => !acts.IsBusy && acts.IsEmpty, 10f)) { yield return b; }
            Do("stun", () => { man.AddHitPoints(0f, 20f, 50f); man.AddStun(0f, 45f, 50f); });
            foreach (bool b in Notice(3, "that a soldier fell unconscious", GroundCombatTranslation.MESSAGE_FALLEN_UNCONSCIOUS, man)) { yield return b; }
        }

        private static IEnumerable<bool> Notice(int n, string what, string words, Entity man)
        {
            string text = string.Format(words, man.Name().value);
            foreach (bool b in Till(() => _read.Contains(text), 12f)) { yield return b; }
            Judge("the host's game to say " + what, _read.Contains(text), "the last notice: " + (_read.LastOrDefault() ?? "none"));
            foreach (bool b in Say("notice " + n + " " + Sum(text))) { yield return b; }
            foreach (bool b in Hear("notice " + n + " read", 20f)) { yield return b; }
        }

        // ---- guest ----

        private static string After(string start)
        {
            string line = Said().LastOrDefault(x => x.StartsWith(start, StringComparison.Ordinal));
            return line == null ? null : line.Substring(start.Length);
        }

        private static IEnumerable<bool> GuestGoals()
        {
            // With the guest there from the start, the host's script waits for its copy. So the host's first line without a battle here means there will be none.
            foreach (bool b in Till(() => BattleMirror.Watching || (GoalPlan == 1 && Said().Count > 0), 150f)) { yield return b; }
            foreach (bool b in Till(() => BattleMirror.Watching, 3f)) { yield return b; }
            Judge("the guest to be in the battle", BattleMirror.Watching, "mirror " + MirrorState.Mode + ", the host said: " + (Said().LastOrDefault() ?? "nothing"));
            if (!BattleMirror.Watching) { yield break; }
            ListenForNotes();
            _until = Time.realtimeSinceStartup + 150f;
            foreach (bool b in Till(() => Ui() == "PlayerControl", 10f)) { yield return b; }
            Tell("the guest " + (BattleClicks.Commanding ? "commands soldiers" : "only watches") + ", screen " + Ui());

            if (GoalPlan == 2) { foreach (bool b in Say("in the battle")) { yield return b; } }
            else
            {
                foreach (bool b in Till(() => After("own ") != null, 60f)) { yield return b; }
                string own = After("own ");
                foreach (bool b in Till(() => BattleGoals.Shown && Sum(Panel(W)) == own, 15f)) { yield return b; }
                Judge("the guest's panel to have been drawn by the host, with the same goals", BattleGoals.Shown && Sum(Panel(W)) == own, "from the host=" + BattleGoals.Shown + ", " + Shown(Panel(W)));
                foreach (bool b in Say("own read")) { yield return b; }
                foreach (bool b in Till(() => Heard("new goals"), 45f)) { yield return b; }
            }
            foreach (bool b in Till(() => Sum(Panel(W)) == Sum(New), 15f)) { yield return b; }
            Judge(GoalPlan == 2 ? "the guest to see goals the host's game wrote before it joined, without a tag" : "the guest to see the host's new goals, without a tag",
                Sum(Panel(W)) == Sum(New), Shown(Panel(W)));

            foreach (bool b in Till(() => !W.IsMutationDelayed(), 5f)) { yield return b; }
            Draw(W, Goal(Objective.Result.Ongoing, "what the guest's copy counted"));
            string who = Reword(W);
            foreach (bool b in Till(() => false, 1f)) { yield return b; }
            Judge("the guest's own game not to cover them", Sum(Panel(W)) == Sum(New), who + Shown(Panel(W)));
            foreach (bool b in Say("new goals read")) { yield return b; }

            foreach (bool b in Till(() => After("again ") != null, 45f)) { yield return b; }
            foreach (bool b in Till(() => Sum(Panel(W)) == After("again "), 15f)) { yield return b; }
            Judge("the guest to follow the next change too", After("again ") != null && Sum(Panel(W)) == After("again ") && Sum(Panel(W)) != Sum(New), Shown(Panel(W)));
            foreach (bool b in Say("again read")) { yield return b; }

            string[] what = { "that a soldier resisted", "that a soldier panicked", "that a soldier fell unconscious" };
            for (int n = 1; n <= what.Length; n++)
            {
                string start = "notice " + n + " ";
                foreach (bool b in Till(() => After(start) != null, 60f)) { yield return b; }
                string sum = After(start);
                foreach (bool b in Till(() => _read.Any(t => Sum(t) == sum), 12f)) { yield return b; }
                Judge("the guest to read once " + what[n - 1], _read.Count(t => Sum(t) == sum) == 1, _read.Count(t => Sum(t) == sum) + " times, the last notice: " + (_read.LastOrDefault() ?? "none"));
                foreach (bool b in Say(start + "read")) { yield return b; }
            }
            // Two of the same at once are one for the game too. One that comes after the first has gone would be read twice.
            foreach (bool b in Till(() => false, 4f)) { yield return b; }
            Judge("no notice to come a second time", _read.Count > 0 && _read.Distinct().Count() == _read.Count, string.Join(" | ", _read.ToArray()));
            Judge("a notice about the host's own click to stay on the host", !_read.Contains(Click), _read.Count + " notices read");
        }
    }
}
#endif
