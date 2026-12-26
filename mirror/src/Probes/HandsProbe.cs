#if X2COOP_PROBES
// Xenonauts 2 Co-op: Nash Doggers. Test builds only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Artitas;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using Common.Scripts;
using Common.Systems;
using Common.UI.DataStructures;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Orders;
using X2Coop.Research;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Xenonauts.Strategy.UI.Elements.Project;
using Xenonauts.Strategy.UI.Elements.Project.Research;
using Recruits = Strategy.UI.Elements.Soldiers.SoldiersRecruitElement;

namespace X2Coop.Probes
{
    /// <summary>
    /// Two hidden games: the host has a window or a yes/no box open, the guest's order changes what it is about, and
    /// only then the host presses the button. Before 0.2.1 the host's game closed itself at that moment.
    /// Probe builds only. -x2coop.hands=1 on both sides; the host also needs -x2coop.buildBaseMs=3000
    /// -x2coop.researchUnlock=4 and guestBuild, guestResearch, guestEngineering, guestAircraft = 1.
    /// The host plays the script and asks the guest for one order at a time, by small files next to the two game folders.
    ///
    /// Every check writes "hands-NAME: ok ..." or "hands-NAME: WRONG expected ... got ...", the host ends with
    /// "hands: end ok=N wrong=N" and closes its game; good is ok=25 wrong=0. No end line = the host's game closed itself:
    /// that is the bug. (A button this script presses itself throws into the script instead: "hands-script: WRONG". The part
    /// it was in ends there, the parts after it still run.) The guest ends with "hands: end guest, orders=11 wrong=0".
    ///
    /// What to take out of the mod to see a check fail:
    ///   hire-old-list, dismiss-shift, crew-*    HostHands.Apply: the line of Hire, of Fire, of Transfer
    ///   research-wait, research-yes             ResearchLink.OnOrder: "_hostDeciding = ..."
    ///   build-wait, workshop-wait, launch-wait  the HostHands.Deciding test in BuildLink, EngineeringLink, AircraftLink
    ///   launch-crew, launch-soldiers            AircraftLink.HostHasThem
    /// </summary>
    internal static class HandsProbe
    {
        private static readonly bool On = DebugSettings.GetInt("hands", 0) != 0;
        private static readonly bool IsHost = Environment.GetCommandLineArgs().Contains("-x2coop-host");
        private static readonly Stack<IEnumerator> Running = new Stack<IEnumerator>();
        private static Runtime.Runner _runner;
        private static float _wakeAt;
        private static int _ok, _wrong, _asked;
        private static bool _began, _met;
        private static string _dir, _answer;

        private static float Now { get { return Time.realtimeSinceStartup; } }

        internal static void Tick(Runtime.Runner runner)
        {
            if (!On || runner == null || runner.Transport == null || Now < _wakeAt || Log.FilePath == null) { return; }
            _runner = runner;
            try
            {
                if (!_began)
                {
                    _began = true;
                    _dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), Path.Combine("..", "..")));
                    Log.Info("hands: begin " + (IsHost ? "host" : "guest"));
                    Running.Push(IsHost ? Host() : Guest());
                }
                if (Running.Count == 0) { return; }
                IEnumerator top = Running.Peek();
                if (!top.MoveNext()) { Running.Pop(); return; }
                if (top.Current is IEnumerator) { Running.Push((IEnumerator)top.Current); }
                else if (top.Current is float) { _wakeAt = Now + (float)top.Current; }
            }
            catch (Exception ex)
            {
                Exception real = ex.InnerException ?? ex;
                Log.Exception("hands", real);
                Check("script", false, "no exception", real.GetType().Name + " " + real.Message);
                // Only the part that threw is over: every part opens its own screen, so the next one can still tell something.
                bool whole = Running.Count < 2;
                while (Running.Count > 1) { Running.Pop(); }
                if (whole) { Running.Clear(); if (IsHost) { Running.Push(End()); } }
            }
        }

        private static bool Check(string name, bool good, string expected, string got)
        {
            if (good) { _ok++; Log.Info("hands-" + name + ": ok " + got); }
            else { _wrong++; Log.Warn("hands-" + name + ": WRONG expected " + expected + " got " + got); }
            return good;
        }

        private static IEnumerator Until(Func<bool> what, float seconds)
        {
            for (float from = Now; !(_met = what()) && Now - from < seconds;) { yield return 0.1f; }
        }

        private static void Put(string file, string text)
        {
            string path = Path.Combine(_dir, "hands-" + file);
            File.WriteAllText(path + ".part", text);
            File.Move(path + ".part", path);
        }

        private static bool There(string file) { return File.Exists(Path.Combine(_dir, "hands-" + file)); }
        private static string Get(string file) { return File.ReadAllText(Path.Combine(_dir, "hands-" + file)); }

        // ------------------------------------------------------------------ the guest: one order when asked

        private static IEnumerator Guest()
        {
            while (MirrorState.Mode != MirrorMode.Active || BuildLink.GuestView == null || BuildLink.GuestView.Bases.Length == 0
                || !BuildLink.GuestView.Hires.Any(h => h.Action == BuildAction.HireSoldier) || EngineeringLink.GuestView == null
                || ResearchLink.GuestView == null || ResearchLink.GuestView.Keys.Length < 3 || AircraftGuest.View == null
                || !AircraftGuest.View.Items.Any(i => i.Kind == AircraftKind.Aircraft && i.CanOrder)) { yield return 0.5f; }
            Log.Info("hands: the guest has all four lists");
            Put("ready", "");
            for (int n = 1; ; n++)
            {
                while (!There("ask-" + n))
                {
                    if (There("end")) { Log.Info("hands: end guest, orders=" + (n - 1) + " wrong=" + _wrong); yield break; }
                    yield return 0.1f;
                }
                string[] ask = Get("ask-" + n).Split(' ');
                int[] with = ask.Skip(1).Select(int.Parse).ToArray();
                string said = null;
                // A list that is a moment old is refused; a player would try again too.
                for (int again = 0; again < 8 && (said == null || said.Contains("changed") || said.StartsWith("Asking") || said == "not listed"); again++)
                {
                    if (again > 0) { yield return 1f; }
                    yield return Until(() => !Waiting(ask[0]), 12f);
                    said = Try(ask[0], with) ?? "sent";
                    if (said != "sent") { continue; }
                    yield return Until(() => !Waiting(ask[0]), 12f);
                    said = Text(ask[0]);
                }
                Log.Info("hands: asked for " + string.Join(" ", ask) + " -> " + said);
                Put("answer-" + n, said ?? "nothing");
            }
        }

        private static bool Waiting(string what)
        {
            return what == "research" ? ResearchLink.Waiting : what == "make" ? EngineeringLink.Waiting : what == "launch" ? AircraftGuest.Waiting : BuildLink.Waiting;
        }

        private static string Text(string what)
        {
            return what == "research" ? ResearchLink.GuestText : what == "make" ? EngineeringLink.GuestText : what == "launch" ? AircraftGuest.Text : BuildLink.GuestText;
        }

        /// <summary>An order that throws is an answer too, or the host would wait for every one after it.</summary>
        private static string Try(string what, int[] with)
        {
            try { return Order(what, with); }
            catch (Exception ex)
            {
                Log.Exception("hands order", ex);
                return "threw " + ex.GetType().Name;
            }
        }

        /// <summary>Null when it is on its way.</summary>
        private static string Order(string what, int[] with)
        {
            int id = with.Length > 0 ? with[0] : 0;
            if (what == "research")
            {
                int at = Array.IndexOf(ResearchLink.GuestView.Ids, id);
                if (at < 0) { return "not listed"; }
                ResearchLink.Order(ResearchLink.GuestView.Keys[at]);
                return null;
            }
            if (what == "make")
            {
                EngineeringViewMsg v = EngineeringLink.GuestView;
                if (v.Items.Length == 0 || v.Bases.Length == 0) { return "not listed"; }
                EngineeringBase shop = v.Bases.FirstOrDefault(b => b.Can.Contains((byte)1)) ?? v.Bases[0];
                return EngineeringLink.Order(EngineeringAction.AddUnstaffed, shop, v.Items[Math.Max(0, Array.IndexOf(shop.Can, (byte)1))].Key, 1) ? null : "not sent";
            }
            if (what == "launch")
            {
                AircraftItem plane = AircraftGuest.View.Items.FirstOrDefault(i => i.Kind == AircraftKind.Aircraft && i.Id == id);
                if (plane.Key == 0) { return "not listed"; }
                return AircraftGuest.Order(AircraftAction.Launch, new[] { plane.Key }, 0, new Vector2(with[1] / 1000f, with[2] / 1000f)) ? null : "not sent";
            }
            BuildViewMsg view = BuildLink.GuestView;
            var o = new BuildOrderMsg { Action = BuildAction.HireStaff, BaseKey = view.Bases.FirstOrDefault(b => b.Entity == id).Key, Target = BuildLink.Scientist, Quantity = 1 };
            if (what == "hire")
            {
                o.Action = BuildAction.HireSoldier;
                o.Target = view.Hires.FirstOrDefault(h => h.Action == BuildAction.HireSoldier && h.Entity == with[1]).Key;
            }
            if (o.BaseKey == 0 || o.Target == 0) { return "not listed"; }
            return BuildLink.Order(_runner, o) ? null : "not sent";
        }

        // ------------------------------------------------------------------ the host

        private static World W { get { return ScreenGuard.StrategyWorld; } }
        private static Entity _site; // the first base, the one with people in it
        private static Entity Site { get { return _site ?? (_site = Bases.OrderByDescending(b => b.HasAssignedPersonnel() ? b.AssignedPersonnel().Values.Count : 0).First()); } }
        private static IEnumerable<Entity> Bases { get { return W.GetSystem<GeoBaseSystem>().GetAliveGeoBases(); } }
        private static Entity Me { get { return W.GetPlayer(XenonautsConstants.Players.XENONAUT); } }
        private static List<Entity> People { get { return Site.HasAssignedPersonnel() ? Site.AssignedPersonnel().Values.ToList() : new List<Entity>(); } }
        private static float Cash { get { return Me.Cash().Value; } }
        private static string Whole { get { return W.IsInIllegalState ? ", the world is broken" : ""; } }
        private static string Is(Entity e) { return !e.IsAlive() ? "gone" : ((ActorAssignment[])Enum.GetValues(typeof(ActorAssignment))).Where(s => e.ActorAssignmentStateMachine().IsInState(s)).Select(s => s.ToString()).FirstOrDefault() ?? "?"; }

        private static T Shown<T>() where T : MonoBehaviour { return Resources.FindObjectsOfTypeAll<T>().First(x => x.gameObject.scene.IsValid()); }

        private static void Press(object screen, Type from, string button, params object[] with)
        {
            var m = AccessTools.DeclaredMethod(from, button);
            Array.Resize(ref with, m.GetParameters().Length); // what a click would bring along is null here
            Log.Info("hands: the host presses " + button);
            m.Invoke(screen, with);
        }

        /// <summary>The button of the box in front.</summary>
        private static bool Answer(Common.Taxonomies.Taxonomy with)
        {
            var open = (IList)AccessTools.Field(typeof(DialogSystem), "_controllerStack").GetValue(W.GetSystem<DialogSystem>());
            return ((IDialogBoxResolver)open[open.Count - 1]).Resolve(with);
        }

        /// <summary>Nobody clicks a hidden game: stories and reports are put away first. So is a yes/no box that a part which
        /// broke off left behind: with it open every order waits, and the checks for waiting would be good for the wrong reason.</summary>
        private static IEnumerator Open(StrategyUIStates screen, IUIParameters with)
        {
            for (int i = 0; i < 5 && W.GetSystem<DialogSystem>().Active; i++)
            {
                if (!Answer(DialogSystem.CANCEL)) { Answer(DialogSystem.ACCEPT); } // a box with one button
                yield return 1f;
            }
            for (int i = 0; i < 20 && MapClock.Shows(W, StrategyUIStates.Modal); i++) { W.HandleTrigger(StrategyUITriggers.Hide); yield return 0.3f; }
            W.QueueTrigger(StrategyUITriggers.MoveTo, with, screen);
            yield return Until(() => MapClock.Shows(W, screen), 8f);
            if (!_met) { Check("open-" + screen, false, "the screen", W.GetSystem<StrategyUISystem>().StateMachine.State.ToString()); }
            yield return 1.5f;
        }

        private static IEnumerator Ask(string what)
        {
            int n = ++_asked;
            Log.Info("hands: ask the guest to " + what);
            Put("ask-" + n, what);
            yield return Until(() => There("answer-" + n), 40f);
            _answer = _met ? Get("answer-" + n) : "no answer";
        }

        private static IEnumerator Host()
        {
            yield return Until(() => There("ready") && W != null && Bases.Count() > 1, 90f);
            if (!Check("ready", _met, "a guest with four lists and two bases", _met ? "both" : "not in time")) { yield return End(); yield break; }
            Me.DeltaCash(5000000f); // two bases have been paid for
            yield return Hire();
            yield return Dismiss();
            yield return Research();
            yield return Launch();
            yield return End();
        }

        private static IEnumerator End()
        {
            Log.Info("hands: end ok=" + _ok + " wrong=" + _wrong);
            if (!There("end")) { Put("end", ""); }
            yield return 2f;
            Application.Quit();
        }

        private static IEnumerator Hire()
        {
            yield return Open(StrategyUIStates.SoldiersRecruit, new Recruits.Parameters(Site));
            var screen = Shown<Recruits>();
            var pool = (Family)AccessTools.Field(typeof(Recruits), "_soldierHiringPool").GetValue(screen);
            var ticked = (List<Entity>)AccessTools.Field(typeof(Recruits), "_selection").GetValue(screen);
            Entity his = pool.ElementAt(0), mine = pool.ElementAt(1);
            Press(screen, typeof(Recruits), "AddOrRemoveFromSelection", his, true);
            yield return Ask("hire " + Site.ID + " " + his.ID);
            Check("hire-guest", _answer.StartsWith("Done") && People.Contains(his), "the guest hires the soldier the host has ticked", _answer + ", " + Is(his));
            int staff = People.Count;
            float cash = Cash;
            Press(screen, typeof(Recruits), "OnHire");
            Check("hire-queued", HostHands.Deciding(W), "a hire that waits for its turn to be seen", HostHands.Deciding(W) ? "seen" : "missed");
            yield return 2f;
            Check("hire-old-list", People.Count == staff && Cash == cash && Is(his) == "Travelling" && !W.IsInIllegalState && ticked.Count == 0,
                "nobody hired twice, nothing paid, the list opened again", "people " + staff + " -> " + People.Count + ", cash " + cash + " -> " + Cash + ", " + Is(his) + ", ticked " + ticked.Count + Whole);
            Press(screen, typeof(Recruits), "AddOrRemoveFromSelection", mine, true);
            Press(screen, typeof(Recruits), "OnHire");
            yield return 2f;
            Check("hire-next", People.Count == staff + 1 && Cash < cash && Is(mine) == "Travelling", "the host hires somebody else as always", "people " + staff + " -> " + People.Count + ", " + Is(mine) + Whole);
        }

        private static IEnumerator Dismiss()
        {
            yield return Open(StrategyUIStates.ResearchRecruit, new GeoBaseContextParameters(Site));
            var screen = Shown<ResearchRecruitElement>();
            var ticked = (List<Entity>)AccessTools.Field(typeof(ProjectRecruitElement), "_fireSelection").GetValue(screen);
            // The first base of a new campaign is full after two soldiers, and the game then refuses the guest's scientist.
            // One who leaves gives back a bed and a place in the laboratory, so the host makes room on this same screen.
            var rules = W.GetSystem<PersonnelManagementSystem>();
            var beds = W.GetSystem<PersonnelCapacitySystem>();
            Entity pool = W.GetSystem<HiringPoolSystem>().GetHiringPool(Me, DivisionTypeComponent.Type.Scientist);
            Func<bool> room = () => rules.CanHire(pool, 1, Site, false).Succeeded;
            Func<string> used = () => beds.GetCurrentLivingCapacityRequirement(Site) + " of " + beds.GetMaxLivingCapacity(Site);
            int all = People.Count, left = 0;
            string full = used();
            for (; left < 4 && !room(); left++)
            {
                Press(screen, typeof(ProjectRecruitElement), "FirePersonnel", 1);
                Press(screen, typeof(ProjectRecruitElement), "HireFireOperation");
                yield return 1.5f;
            }
            Check("dismiss-room", room() && People.Count == all - left && ticked.Count == 0 && !W.IsInIllegalState, "room for one more scientist, one person less for each dismissal",
                (room() ? "room" : rules.CanHire(pool, 1, Site, false).FormattedMessages) + ", dismissed " + left + ", people " + all + " -> " + People.Count + ", beds " + full + " -> " + used() + Whole);

            Press(screen, typeof(ProjectRecruitElement), "FirePersonnel", 1);
            yield return Ask("staff " + Site.ID);
            yield return 0.5f;
            Press(screen, typeof(ProjectRecruitElement), "FirePersonnel", 1);
            Entity who = ticked.FirstOrDefault();
            bool twice = Check("dismiss-list", _answer.StartsWith("Done") && ticked.Count == 2 && Equals(ticked[0], ticked[1]),
                "the guest's new scientist to shift the list, so that one person is in it twice", _answer + ", ticked " + string.Join(" ", ticked.Select(e => e.ID.ToString()).ToArray()));
            int staff = People.Count;
            if (twice)
            {
                string was = Is(who);
                Press(screen, typeof(ProjectRecruitElement), "HireFireOperation");
                yield return 1.5f;
                Check("dismiss-shift", People.Count == staff && People.Contains(who) && Is(who) != "Fired" && ticked.Count == 0 && !W.IsInIllegalState,
                    "nobody dismissed", "people " + staff + " -> " + People.Count + ", " + was + " -> " + Is(who) + ", ticked " + ticked.Count + Whole);
            }
            else // two people, or nobody: the button would rightly dismiss them, which says nothing about a shifted list
            {
                Log.Info("hands: dismiss-shift left out, the list did not shift");
                Press(screen, typeof(ProjectRecruitElement), "HirePersonnel", ticked.Count); // takes the ticks back, one by one
            }
            staff = People.Count;
            Press(screen, typeof(ProjectRecruitElement), "FirePersonnel", 1); // the game takes people on their way first: the guest's new one
            who = ticked.FirstOrDefault();
            string from = who == null ? "nobody" : Is(who);
            Press(screen, typeof(ProjectRecruitElement), "HireFireOperation");
            yield return 1.5f;
            Check("dismiss-next", People.Count == staff - 1 && who != null && !People.Contains(who) && !W.IsInIllegalState, "one person dismissed as always",
                "people " + staff + " -> " + People.Count + ", " + from + " -> " + (who == null ? "nobody" : Is(who)) + Whole);
        }

        private static IEnumerator Research()
        {
            Entity queue = Me.ProjectQueues().Research();
            Func<Entity> now = () => queue.ProjectQueue().Count > 0 ? queue.ProjectQueue()[0].Project().Value : null;
            Func<string> doing = () => now() == null ? "nothing" : now().Name().value;
            while (queue.ProjectQueue().Count > 0) { queue.ProjectQueue().DequeueProject(queue, queue.ProjectQueue()[0]); yield return 0.3f; }
            Entity[] free = W.GetSystem<ResearchSystem>().GetAvailableResearchProjects()
                .Where(p => p.ProjectMeta().Has(ProjectMetaComponent.Type.Cancellable) && queue.ProjectQueue().CanEnqueueProjectSlow(queue, p).Succeeded).Take(3).ToArray();
            if (!Check("research-list", free.Length == 3, "three projects that can be cancelled", free.Length.ToString())) { yield break; }
            Entity task = queue.ProjectQueue().EnqueueProject(queue, free[0]);
            task.AddProgressPoints(0f, 100f, 200000f);
            yield return Open(StrategyUIStates.ResearchQueue, null);
            var box = W.GetSystem<DialogSystem>();
            Press(Shown<ResearchQueueElement>(), typeof(ResearchQueueElement), "EnqueueProject", queue, free[1]);
            Check("research-queued", HostHands.Deciding(W), "a box on its way to be seen", HostHands.Deciding(W) ? "seen" : "missed");
            yield return Until(() => box.Active, 5f);
            // Without the box the guest's orders below would rightly be carried out.
            if (!Check("research-box", box.Active && now() == free[0], "the game's own question", (box.Active ? "open" : "no box") + ", running " + doing())) { yield break; }

            yield return Ask("research " + free[2].ID);
            Check("research-wait", _answer.Contains("busy") && now() == free[0], "the guest to be asked to wait", _answer + ", running " + doing());
            int staff = People.Count;
            yield return Ask("staff " + Site.ID);
            Check("build-wait", _answer.Contains("busy") && People.Count == staff, "the guest to be asked to wait", _answer);
            yield return Ask("make");
            Check("workshop-wait", _answer.Contains("could not take the order now"), "the guest to be asked to wait", _answer);
            Entity jet = Plane(false);
            yield return Ask(Fly(jet));
            Check("launch-wait", _answer.Contains("busy") && Down(jet), "the guest to be asked to wait", _answer);

            Answer(DialogSystem.ACCEPT);
            yield return 1.5f;
            Check("research-yes", now() == free[1] && queue.ProjectQueue().Count == 1 && !W.IsInIllegalState, "the host's Yes to start " + free[1].Name().value, doing() + Whole);
            yield return Until(() => !box.Active, 5f);
            yield return Ask("research " + free[2].ID);
            yield return 0.5f;
            Check("research-after", _answer == "Research started." && now() == free[2], "the guest's order to work again", _answer + ", running " + doing());
        }

        private static bool Down(Entity plane) { return plane.IsInAircraftStateMachine(AircraftStateMachineComponent.States.Grounded); }

        private static Entity Plane(bool dropship)
        {
            return W.GetSystem<XenonautAircraftSystem>().GetXenonautAircraft().First(a => a.IsAlive() && Down(a) && a.DropshipIdentifier().IsNot(DropshipIdentifier.None()) == dropship);
        }

        /// <summary>To a place on the map not far from its base.</summary>
        private static string Fly(Entity plane)
        {
            Vector3 size = StrategyConstants.GEOSCAPE_DIMENSIONS, p = plane.HomeBase().Value.Position().value;
            return "launch " + plane.ID + " " + (int)(Mathf.Repeat(p.x + 0.1f * size.x, size.x) * 1000f) + " " + (int)(p.y * 1000f);
        }

        private static IEnumerator Launch()
        {
            Entity ship = Plane(true), jet = Plane(false);
            GroundTripProbe.Fill(W); // a new campaign's soldiers have no seats yet
            Entity[] crew = StrikeTeamSystem.GetMembersOfStrikeTeam(ship).ToArray();
            Check("crew", crew.Length > 0 && Down(ship), "a dropship with a crew at the base", crew.Length + " people, on the ground " + Down(ship));
            yield return Open(StrategyUIStates.Armory, null);
            yield return Ask(Fly(ship));
            Check("launch-crew", _answer.Contains("busy") && Down(ship), "no launch while the host dresses the crew", _answer);
            yield return Ask(Fly(jet));
            Check("launch-jet", _answer == "Done." && !Down(jet), "an aircraft without a crew to go all the same", _answer);
            yield return Open(StrategyUIStates.SoldiersManage, null);
            yield return Ask(Fly(ship));
            Check("launch-soldiers", _answer.Contains("busy") && Down(ship), "no launch while the host may change the crew", _answer);
            for (int i = 0; i < 4 && Down(ship); i++) // the clock runs on the map, and a story may come up
            {
                yield return Open(StrategyUIStates.GeoscapeMain, null);
                yield return Ask(Fly(ship));
            }
            Check("launch-ship", _answer == "Done." && !Down(ship), "the dropship to go once the host is back on the map", _answer + (crew.Length > 0 ? ", " + Is(crew[0]) : ""));
            if (crew.Length == 0) { yield break; }

            // What the host's Yes and his choice of a base do with people who have left since. The game's own steps, straight away.
            Entity man = crew[0];
            var staff = W.GetSystem<PersonnelManagementSystem>();
            Entity home = ship.HomeBase().Value, other = Bases.First(b => !Equals(b, home));
            Entity pool = W.GetSystem<HiringPoolSystem>().GetHiringPool(Me, DivisionTypeComponent.Type.Soldier);
            staff.Transfer(new[] { man }, other);
            yield return 1f;
            Check("crew-transfer", Is(man) == "OnMission" && home.AssignedPersonnel().Values.Contains(man) && !W.IsInIllegalState, "a soldier in the air to stay", Is(man) + Whole);
            W.HandleEvent(FirePersonnelCommand.ToPool(home, pool, new[] { man }));
            yield return 1f;
            Check("crew-dismiss", Is(man) == "OnMission" && home.AssignedPersonnel().Values.Contains(man) && !W.IsInIllegalState, "a soldier in the air to stay", Is(man) + Whole);
        }
    }
}
#endif
