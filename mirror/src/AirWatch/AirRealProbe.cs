#if X2COOP_PROBES
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Common;
using Common.Content.DataStructures;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using Common.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Probes;
using X2Coop.Replication;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.AirCombat;
using Xenonauts.AirCombat.Core;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Players = Xenonauts.XenonautsConstants.Players;

namespace X2Coop.AirWatch
{
    /// <summary>
    /// Two hidden games play whole interceptions the way a player does. Probe builds only.
    /// -x2coop.airReal=win,lose,auto, the same on both sides. In one campaign, one after the other, each with a new UFO:
    ///   win    engage, and every UFO is destroyed in the fight      lose   engage, and the interceptor is destroyed
    ///   auto   the window's own auto-resolve button, whoever wins
    /// A base with one interceptor plays lose last. -x2coop.airRealSecs=250: the test is over that long after the guest came,
    /// whatever it is doing (20 s more for a part that is nearly through), so that both sides still write their last line.
    /// The host builds a base when there is none, launches the base's own aircraft, lets the clock run until the game says the
    /// target is reached, presses the buttons of the game's own windows, and closes its game at the end. AirCombatProbe
    /// stages its fights instead: it creates aircraft without a flight and the fight without the window.
    /// The two sides tell each other how far they are with small files next to the host and guest folders.
    ///
    /// Every check writes "airreal-NAME: ok ..." or "airreal-NAME: WRONG expected ... got ...", the last line of a side is
    /// "airreal: end ok=N wrong=N". A part that cannot go on says so as a WRONG, and the next one is played.
    ///
    /// The host's checks, in this order: start, base, then for each PART: plane, ufo, launch, reached, window, fight, ended,
    /// result, closed, clock, plane-after, ufo-after, faults, same. The guest's: map, then PART-picture, -gone, -text, -faults.
    ///
    /// What to take out of the mod to see a check fail (the others watch the game, not the mod):
    ///   PART-picture  AirCombatLink.HostTick: the SendPicture line; for auto the AutoResolve line in Look
    ///   PART-gone     AirCombatLink.HostTick: return before the Send when the phase is None
    ///   PART-text     AirCombatLink.Look: the block for StrategyUIStates.AirMissionResult
    ///   PART-faults   AirCombatProbe.Spawn's LinkToHomeBase shows it with -x2coop.airCombat=lose, here nothing of the mod
    ///   PART-same     StateApplier: leave out any component of an aircraft
    /// </summary>
    internal static class AirRealProbe
    {
        private static readonly string[] Plans = (DebugSettings.Get("airReal") ?? string.Empty)
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        private static readonly bool IsHost = Environment.GetCommandLineArgs().Contains("-x2coop-host");

        /// <summary>
        /// Where a UFO appears, in map units from the base. The game calls a UFO reached at 13. The interceptor makes 2.4 units in a
        /// minute, a scout up to 2, and after 48 minutes on a straight course the interceptor has to turn back for want of fuel.
        /// From 20 units, launched within five minutes, it reaches all 15 UFO courses of the old logs. From the next city, 40 units
        /// away, it reached 7 of them when launched after a quarter of an hour, and none after an hour.
        /// </summary>
        private const float UfoStart = 20f;

        private static readonly FieldInfo Faults = AccessTools.Field(typeof(MirrorFirewall), "_faultsLogged");
        private static readonly FieldInfo Fatal = AccessTools.Field(typeof(Reports.ReportLink), "_fatal");

        private static readonly Stack<IEnumerator> Running = new Stack<IEnumerator>();
        private static Runtime.Runner _runner;
        private static float _wakeAt, _end = float.MaxValue, _heldSince;
        private static int _ok, _wrong, _faults;
        private static bool _began, _met, _finishing, _faulted;
        private static string _dir, _part = "script";

        private static float Now { get { return Time.realtimeSinceStartup; } }

        internal static void Tick(Runtime.Runner runner)
        {
            if (Plans.Length == 0 || runner == null || runner.Transport == null || Log.FilePath == null) { return; }
            _runner = runner;
            try
            {
                if (!_began)
                {
                    _began = true;
                    _dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), Path.Combine("..", "..")));
                    Log.Info("airreal: begin " + (IsHost ? "host" : "guest") + " parts=" + string.Join(",", Plans));
                    Application.quitting += Quitting;
                    Running.Push(IsHost ? Host() : Guest());
                }
                LookForFaults();
                if (Now > _end + 20f && !_finishing)
                {
                    Wrong(_part + "-script", "the test to be over in time", "still at it " + (Now - _end).ToString("0") + " s after its end");
                    Running.Clear();
                    _wakeAt = 0f;
                    Running.Push(Finish());
                }
                if (Running.Count == 0 || Now < _wakeAt) { return; }
                IEnumerator top = Running.Peek();
                if (!top.MoveNext()) { Running.Pop(); return; }
                if (top.Current is IEnumerator) { Running.Push((IEnumerator)top.Current); }
                else if (top.Current is float) { _wakeAt = Now + (float)top.Current; }
            }
            catch (Exception ex)
            {
                Exception real = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                Log.Exception("airreal", real);
                Wrong(_part + "-script", "no exception", real.GetType().Name + " " + real.Message);
                // Only the part that threw is over. The first on the stack is the whole script: it goes on with the next part.
                bool whole = Running.Count < 2;
                while (Running.Count > 1) { Running.Pop(); }
                if (whole) { Running.Clear(); if (!_finishing) { Running.Push(Finish()); } }
            }
        }

        // ------------------------------------------------------------------ the log and the other side

        private static void Ok(string name, string text) { _ok++; Log.Info("airreal-" + name + ": ok " + text); }

        private static void Wrong(string name, string expected, string got)
        {
            _wrong++;
            Log.Warn("airreal-" + name + ": WRONG expected " + expected + " got " + got);
        }

        private static bool Check(string name, bool good, string expected, string got)
        {
            if (good) { Ok(name, got); } else { Wrong(name, expected, got); }
            return good;
        }

        /// <summary>
        /// The game goes on for a moment after an error of its own and then closes, so this is looked at every frame.
        /// One WRONG for each part: the first error brings others with it, and all of them are in the log.
        /// </summary>
        private static void LookForFaults()
        {
            int faults = (int)Faults.GetValue(null);
            var fatal = (Exception)Fatal.GetValue(null);
            if (_faulted || (faults == _faults && fatal == null)) { return; }
            _faulted = true;
            Wrong(_part + "-faults", "no error in the game", fatal != null ? "the game closes itself: " + fatal.GetType().Name + " " + fatal.Message
                : faults - _faults + " new, see \"game fault in an event\" above");
        }

        /// <summary>After a part. The next one starts from a clean sheet.</summary>
        private static void NoFaults()
        {
            LookForFaults();
            if (!_faulted) { Ok(_part + "-faults", "no error in the game"); }
            _faults = (int)Faults.GetValue(null);
            _faulted = Fatal.GetValue(null) != null;
        }

        private static void Quitting()
        {
            if (_finishing) { return; }
            LookForFaults();
            _finishing = true;
            if (IsHost) { Wrong(_part + "-script", "the script to get to its end", "the game closing before that"); }
            Log.Info("airreal: end ok=" + _ok + " wrong=" + _wrong);
            // The run stops the guest a moment after the host is gone. This is its sign to write its last line now.
            try { if (_dir != null) { Tell("done-" + (IsHost ? "host" : "guest")); } }
            catch (Exception ex) { Log.Exception("airreal", ex); }
        }

        /// <summary>Waits for something. _met says whether it came. Only a miss is logged as a check.</summary>
        private static IEnumerator Need(Func<bool> what, float seconds, string name, string expected)
        {
            float from = Now;
            while (!(_met = what()) && Now - from < seconds && !Told("done-" + (IsHost ? "guest" : "host"))) { yield return 0.1f; }
            string took = " after " + (Now - from).ToString("0.0") + " s";
            if (_met) { Log.Info("airreal: " + name + " there" + took); }
            else { Wrong(name, expected, "nothing" + took + " role=" + _runner.Transport.CurrentRole + " mode=" + MirrorState.Mode + " guest=" + SessionHost.HasGuest); }
        }

        private static void Tell(string what, string text = "")
        {
            string path = Path.Combine(_dir, "airreal-" + what);
            File.WriteAllText(path + ".part", text);
            File.Delete(path);
            File.Move(path + ".part", path);
            Log.Info("airreal: tell " + what + (text.Length > 0 ? "=" + text : ""));
        }

        private static bool Told(string what) { return File.Exists(Path.Combine(_dir, "airreal-" + what)); }

        private static string Read(string what) { return File.ReadAllText(Path.Combine(_dir, "airreal-" + what)); }

        private static IEnumerator Finish()
        {
            _finishing = true;
            Log.Info("airreal: end ok=" + _ok + " wrong=" + _wrong);
            Tell("done-" + (IsHost ? "host" : "guest"));
            if (!IsHost) { yield break; } // the host's end closes the run
            for (float from = Now; !Told("done-guest") && Now - from < 20f;) { yield return 0.5f; }
            yield return 1f;
            Log.Info("airreal: closing the game");
            Application.Quit();
        }

        private static bool OnMap
        {
            get
            {
                var sm = XenonautsMain.Instance != null ? XenonautsMain.Instance.ScreenManager : null;
                return sm != null && !sm.IsTransitioning && sm.CurrentScreen == GameScreens.Strategy && ScreenGuard.IsOnStrategy
                    && SafetyProbe.Geo() != default(DateTime);
            }
        }

        private static T Page<T>() where T : MonoBehaviour { return UnityEngine.Object.FindObjectsOfType<T>().FirstOrDefault(p => p.isActiveAndEnabled); }

        // ------------------------------------------------------------------ the host's player

        private static StrategyUIStates Open(World w) { return w.GetSystem<StrategyUISystem>().StateMachine.State; }

        /// <summary>The game says that the interceptor has reached the UFO, or the UFO the interceptor.</summary>
        private static bool Reached(StrategyUIStates s) { return s == StrategyUIStates.AirUFOIntercepted || s == StrategyUIStates.AirSquadronIntercepted; }

        /// <summary>
        /// Hears people out, closes every window and lets the time run. A window that is about to open gets its chance first:
        /// to reach a UFO stops the clock a frame before its window is there, and starting it again would fly past.
        /// </summary>
        private static void Keep(World w, int speed)
        {
            if (w.Disposed) { throw new InvalidOperationException("the map is gone"); }
            // While a conversation waits the game opens no other window at all. A new campaign starts with one.
            if (GroundTripProbe.Talking(w)) { return; }
            StrategyUIStates s = Open(w);
            bool coming = s == StrategyUIStates.Modal || (s == StrategyUIStates.GeoscapeMain && GroundTripProbe.Waiting(w) > 0);
            if (!coming) { _heldSince = 0f; }
            else if (_heldSince == 0f) { _heldSince = Now; return; }
            else if (Now - _heldSince < 3f) { return; }
            UfoProbe.KeepClockRunning(w, speed);
        }

        private static IEnumerator Clock(World w, int speed, float seconds)
        {
            for (float from = Now; Now - from < seconds;)
            {
                Keep(w, speed);
                yield return 0.25f;
            }
        }

        /// <summary>What a click on a button of the game calls. An error in it is the game's, not the script's.</summary>
        private static bool Press(string name, Action click)
        {
            Log.Info("airreal: press " + name);
            try { click(); return true; }
            catch (Exception ex)
            {
                Log.Exception("airreal press " + name, ex);
                Wrong(_part + "-press", "the button " + name + " to work", ex.GetType().Name + " " + ex.Message);
                return false;
            }
        }

        /// <summary>"This UFO is over water, there will be no crash site": yes.</summary>
        private static void SayYes(World w)
        {
            var box = w.GetSystem<DialogSystem>();
            if (box == null || !box.Active) { return; }
            var open = (IList)AccessTools.Field(typeof(DialogSystem), "_controllerStack").GetValue(box);
            if (open.Count == 0) { return; }
            var top = (Common.Scripts.IDialogBoxResolver)open[open.Count - 1];
            Log.Info("airreal: asked \"" + Traverse.Create(top).Property("Target").Field("title").GetValue() + "\", says yes taken=" + top.Resolve(DialogSystem.ACCEPT));
        }

        private static bool InState(World w, ACStates state)
        {
            World ac = AirCombatProbe.CombatWorld(w);
            ACLogicSystem logic = ac != null ? ac.GetSystem<ACLogicSystem>() : null;
            return logic != null && logic.StateMachine != null && logic.StateMachine.IsInState(state);
        }

        private static bool Flying(Entity e) { return e.IsAlive() && e.IsInAircraftStateMachine(AircraftStateMachineComponent.States.Airborne); }

        /// <summary>The interceptors of all bases, in the air, in repair or on order too. Not the dropships.</summary>
        private static List<Entity> Fighters(World w)
        {
            return w.GetSystem<XenonautAircraftSystem>().GetXenonautAircraft().Where(a => a.IsAlive() && a.HasHomeBase()
                && !a.DropshipIdentifier().IsNot(Xenonauts.Common.Components.DropshipIdentifier.None())).ToList();
        }

        /// <summary>
        /// The hangar's button for an aircraft that was shot down: a new one in a day. The auto-resolve may lose the only interceptor,
        /// and the part after it needs one.
        /// </summary>
        private static bool Rush(World w)
        {
            var hangar = w.GetSystem<XenonautAircraftSystem>();
            List<Entity> lost = Fighters(w).Where(a => a.IsInAircraftStateMachine(AircraftStateMachineComponent.States.Replacing)).ToList();
            foreach (Entity a in lost)
            {
                // Not again: it is refused once no more than that day is left.
                if (hangar.CanUnlockRushReplaceAircraft(a).Failed || hangar.CanAffordRushReplaceAircraft(a).Failed) { continue; }
                Log.Info("airreal: paying for a quick replacement of " + Show(a));
                hangar.RushReplaceAircraft(a);
            }
            return lost.Count > 0;
        }

        private static string Show(Entity e)
        {
            string s = UfoProbe.Show(e);
            if (!e.IsAlive()) { return s; }
            return s + (e.HasHitPoints() ? " hp=" + e.HitPoints().Value.ToString("0") + "/" + e.HitPoints().Maximum.ToString("0") : "")
                + (e.HasFuel() ? " fuel=" + e.Fuel().Value.ToString("0") + "/" + e.Fuel().Maximum.ToString("0") : "")
                + (e.HasSquadron() ? " squadron=" + e.Squadron().Value.ID : "");
        }

        private static string ShowAll(IEnumerable<Entity> all) { return "[" + string.Join(" | ", all.Select(a => Show(a)).ToArray()) + "]"; }

        // ------------------------------------------------------------------ the host

        private static IEnumerator Host()
        {
            WorldHash.PeerDumpDir = Path.Combine(_dir, Path.Combine("guest", "Logs"));
            yield return Need(() => OnMap, 120f, "start", "the host's campaign on the map");
            if (!_met) { yield return Finish(); yield break; }
            yield return 3f;
            World w = ScreenGuard.StrategyWorld;
            if (!UfoProbe.Bases(w).Any())
            {
                var sys = w.GetSystem<GeoBaseSystem>();
                Entity city = UfoProbe.Cities(w).First(c => !sys.CanBuildGeoBaseHere(c.Position().value, true).Failed);
                Log.Info("airreal: base " + UfoProbe.Show(sys.BuildGeoBase("Test Base", city.Position().value)));
            }
            HostScript.HoldGameOver();
            yield return Need(() => HostScript.Ready(_runner) && Told("here"), 180f, "guest", "a guest on the map");
            if (!_met) { yield return Finish(); yield break; }
            _end = Now + DebugSettings.GetInt("airRealSecs", 250);

            // A new campaign opens with a story and its windows, and they hold back every other one.
            float from = Now, quiet = 0f;
            while (Now - from < 30f && quiet < 1f)
            {
                Keep(w, 0);
                yield return 0.25f;
                quiet = Open(w) == StrategyUIStates.GeoscapeMain && GroundTripProbe.Waiting(w) == 0 ? quiet + 0.25f : 0f;
            }
            Check("start", quiet >= 1f, "the map without a story or window in front", Open(w) + " waiting=" + GroundTripProbe.Waiting(w)
                + " after " + (Now - from).ToString("0.0") + " s");
            for (from = Now; Fighters(w).Count == 0 && Now - from < 30f;) { Keep(w, 1); yield return 0.25f; }
            List<Entity> all = Fighters(w);
            Check("base", all.Count > 0, "a base with an interceptor of its own", UfoProbe.Bases(w).Count() + " base(s), interceptors " + ShowAll(all));

            // With one interceptor there is nothing to fly with after a lost fight, until the game brings a new one.
            string[] order = all.Count > 1 ? Plans : Plans.OrderBy(p => p == "lose" ? 1 : 0).ToArray();
            Log.Info("airreal: order " + string.Join(",", order));
            for (int n = 0; n < order.Length; n++)
            {
                string plan = order[n];
                int same = order.Take(n).Count(p => p == plan);
                _part = same > 0 ? plan + (same + 1) : plan;
                Tell("begin-" + n, _part);
                if (plan != "win" && plan != "lose" && plan != "auto") { Wrong(_part, "win, lose or auto", "a part that does not exist"); }
                else if (Now > _end - 45f) { Wrong(_part, "the part to be played", "no time left after " + n + " part(s)"); }
                else
                {
                    yield return Play(w, n, plan);
                    if (!Told("over-" + n)) { Tell("over-" + n, "none"); }
                    yield return TidyUp(w);
                    NoFaults();
                    yield return Same();
                }
                if (!Told("over-" + n)) { Tell("over-" + n, "none"); }
                yield return Need(() => Told("seen-" + n), 30f, _part + "-guest", "the guest to finish this part");
            }
            _part = "script";
            yield return Finish();
        }

        private static IEnumerator Play(World w, int n, string plan)
        {
            string part = _part;
            var squads = w.GetSystem<XenonautSquadronSystem>();

            // 1. An aircraft of the base. After a fight it lands and is fuelled within minutes; a lost one is replaced after a day.
            Entity jet = null;
            float from = Now;
            while (jet == null && Now - from < 60f)
            {
                float took = Now - from;
                jet = AirCombatProbe.Interceptors(w).FirstOrDefault(a => a.Fuel().AtMaximum() || took > 30f);
                if (jet == null) { Keep(w, Rush(w) ? 3 : took < 10f ? 1 : took < 25f ? 2 : 3); yield return 0.25f; }
            }
            if (!Check(part + "-plane", jet != null, "an interceptor ready at the base", (jet != null ? Show(jet) : ShowAll(Fighters(w)))
                + " after " + (Now - from).ToString("0") + " s")) { yield break; }

            // 2. A UFO from the game's own mission, and on the radar. The slowest clock, a second for each step: at the next one
            // a quarter of a second is twelve minutes, and the UFO is out of reach before it is even launched against.
            var known = new HashSet<int>(UfoProbe.Ufos(w).Select(u => u.ID));
            UfoProbe.Spawn(w, UfoStart);
            Entity ufo = null;
            for (from = Now; ufo == null && Now - from < 15f;)
            {
                Keep(w, 0);
                yield return 0.25f;
                ufo = UfoProbe.Ufos(w).FirstOrDefault(u => !known.Contains(u.ID) && u.HasPosition() && Flying(u));
            }
            if (!Check(part + "-ufo", ufo != null, "a new UFO in the air", ufo != null ? UfoProbe.Show(ufo) : ShowAll(UfoProbe.Ufos(w)))) { yield break; }
            // The radar looks when a mission begins and every ten minutes of the campaign, which are twelve seconds on this clock.
            for (from = Now; ufo.IsAlive() && !ufo.DetectionState().isDetected && Now - from < 6f;) { Keep(w, 0); yield return 0.1f; }
            if (ufo.IsAlive() && ufo.DetectionState().isDetected) { Log.Info("airreal: the game's radar sees it"); }
            else if (ufo.IsAlive())
            {
                Log.Info("airreal: the game's radar does not see it, marking it detected for good");
                var d = ufo.DetectionState();
                ufo.AddDetectionState(true, true, d.isSticky, d.isQuantum);
                yield return Clock(w, 0, 0.75f); // its window
            }

            // 3. What the launch window's button does.
            var can = squads.CanCreateSquadronAndLaunch(new[] { jet }, ufo);
            if (can.Succeeded) { squads.CreateSquadronAndLaunch(new[] { jet }, ufo); }
            for (from = Now; can.Succeeded && !(jet.HasSquadron() && Flying(jet)) && !Reached(Open(w)) && Now - from < 5f;) { Keep(w, 0); yield return 0.1f; }
            if (!Check(part + "-launch", jet.HasSquadron() && Flying(jet), "the interceptor in the air", Show(jet) + " allowed=" + can.Succeeded + " " + can.FormattedMessages)) { yield break; }
            Entity team = jet.Squadron().Value;

            // 4. Until the game says it is there.
            DateTime geo = SafetyProbe.Geo();
            float say = Now + 3f;
            for (from = Now; !Reached(Open(w)) && Now - from < 60f && Flying(jet) && ufo.IsAlive();)
            {
                Keep(w, 1);
                if (Now > say) { say = Now + 3f; Log.Info("airreal: chasing " + Far(jet, ufo) + " " + Show(jet) + " after " + UfoProbe.Show(ufo)); }
                yield return null;
            }
            if (!Check(part + "-reached", Reached(Open(w)), "the game's window that the UFO is reached", Open(w) + " after " + (Now - from).ToString("0.0") + " s and "
                + (SafetyProbe.Geo() - geo).TotalMinutes.ToString("0") + " min of the campaign, " + Far(jet, ufo))) { yield break; }

            // 5. Its button: engage or auto-resolve.
            yield return 2f;
            MonoBehaviour page = null;
            for (from = Now; page == null && Now - from < 5f;)
            {
                page = (MonoBehaviour)Page<AirUFOInterceptedElement>() ?? Page<AirSquadronInterceptedElement>();
                if (page == null) { yield return 0.25f; }
            }
            string name = plan == "auto" ? "simulateButton" : "engageButton";
            var button = page != null ? Traverse.Create(page).Field(name).GetValue<UnityEngine.UI.Button>() : null;
            if (!Check(part + "-window", button != null, "the window with its " + name, page == null ? "no window, " + Open(w) : page.GetType().Name
                + (button == null ? " without it" : " " + name + (button.interactable ? " can be pressed" : " is off in this campaign's difficulty, pressed all the same")))) { yield break; }
            if (!Press(name, () => button.onClick.Invoke())) { yield break; }

            // 6. The fight. An auto-resolve is over in less than a second, so every frame is looked at.
            string driver = null;
            for (from = Now; driver == null && Now - from < 25f;)
            {
                object d = AirCombatProbe.Driver(w);
                if (d != null) { driver = d.GetType().Name; break; }
                StrategyUIStates s = Open(w);
                if (s == StrategyUIStates.AirMissionResult) { driver = "over already"; break; }
                SayYes(w);
                if (!GroundTripProbe.Talking(w) && s != StrategyUIStates.GeoscapeMain && s != StrategyUIStates.Modal && s != StrategyUIStates.AirCombat && !Reached(s))
                {
                    Log.Info("airreal: closing " + s + " before the fight");
                    w.HandleTrigger(StrategyUITriggers.Hide);
                }
                yield return null;
            }
            if (!Check(part + "-fight", driver != null, "a fight", (driver ?? "none") + " after " + (Now - from).ToString("0.0") + " s, " + Open(w)
                + " waiting=" + GroundTripProbe.Waiting(w))) { yield break; }
            if (plan != "auto")
            {
                for (from = Now; !InState(w, ACStates.Deploy) && !InState(w, ACStates.Combat) && Now - from < 15f;) { yield return 0.1f; }
                yield return 2f; // a player looks at the formation
                World ac = AirCombatProbe.CombatWorld(w);
                if (ac != null) { ac.HandleEvent(new ACChangeSpeedCommand(ACChangeSpeedCommand.Options.SpecifiedSpeed, 2)); }
                for (from = Now; !InState(w, ACStates.Combat) && AirCombatProbe.Driver(w) != null && Now - from < 10f;) { yield return 0.1f; }
                for (from = Now; InState(w, ACStates.Combat) && Now - from < 4f;) { yield return 0.1f; }
                if (InState(w, ACStates.Combat))
                {
                    AirCombatProbe.Destroy(ac, ac.GetPlayer(plan == "lose" ? Players.XENONAUT : Players.ALIEN));
                    Log.Info("airreal: destroyed the " + (plan == "lose" ? "interceptor" : "UFO"));
                }
                else { Log.Warn("airreal: the fight was over, or never began, before one side could be destroyed"); }
            }
            for (from = Now; AirCombatProbe.Driver(w) != null && Now - from < 40f;) { yield return 0.1f; }
            if (!Check(part + "-ended", AirCombatProbe.Driver(w) == null, "the fight to end", "after " + (Now - from).ToString("0.0") + " s")) { yield break; }

            // 7. The result window: read it, press its button.
            AirMissionResultElement result = null;
            for (from = Now; result == null && Now - from < 20f;)
            {
                StrategyUIStates s = Open(w);
                if (s == StrategyUIStates.AirMissionResult) { result = Page<AirMissionResultElement>(); }
                else if (!GroundTripProbe.Talking(w) && s != StrategyUIStates.GeoscapeMain && s != StrategyUIStates.Modal && s != StrategyUIStates.AirCombat)
                {
                    Log.Info("airreal: closing " + s + " before the result");
                    w.HandleTrigger(StrategyUITriggers.Hide);
                }
                if (result == null) { yield return 0.1f; }
            }
            AirCombatEnd end = AirCombatLink.LastEnd;
            AirCombatEnd wanted = plan == "win" ? AirCombatEnd.UfoDestroyed : plan == "lose" ? AirCombatEnd.UfoVictory : end;
            string title = result != null ? Text(result, "titleText") : "", outcome = result != null ? Text(result, "outcomeText") : "";
            Check(part + "-result", result != null && end == wanted && end != AirCombatEnd.Unknown && outcome == Sentence(end),
                "the result window with " + (wanted == AirCombatEnd.Unknown ? "an outcome" : wanted + " \"" + Sentence(wanted) + "\""),
                result == null ? "no window, " + Open(w) + " waiting=" + GroundTripProbe.Waiting(w) : end + " \"" + title + "\" \"" + outcome + "\"");
            if (result == null) { yield break; }
            yield return 3f;
            if (!Press("acceptButton", () => Traverse.Create(result).Field("acceptButton").GetValue<Common.UI.Unity.GHIButton>().onLeftClick.Invoke(null))) { yield break; }
            for (from = Now; Open(w) == StrategyUIStates.AirMissionResult && Now - from < 5f;) { yield return 0.1f; }
            Check(part + "-closed", Open(w) != StrategyUIStates.AirMissionResult, "the result window closed by its button", Open(w).ToString());
            Tell("over-" + n, end.ToString());

            // 8. The campaign goes on.
            geo = SafetyProbe.Geo();
            for (from = Now; (SafetyProbe.Geo() - geo).TotalMinutes < 30 && Now - from < 15f;) { Keep(w, 1); yield return 0.1f; }
            Check(part + "-clock", (SafetyProbe.Geo() - geo).TotalMinutes >= 30, "the clock to run again", (SafetyProbe.Geo() - geo).TotalMinutes.ToString("0") + " min in "
                + (Now - from).ToString("0.0") + " s, " + Open(w));
            if (end == AirCombatEnd.UfoEscaped && team.IsAlive() && Flying(jet))
            {
                Log.Info("airreal: the UFO got away, calling the interceptor home"); // it would go after it again
                XenonautSquadronSystem.MoveSquadronToTarget(team, jet.HomeBase().Value);
            }
            bool lost = end == AirCombatEnd.UfoVictory;
            for (from = Now; !(lost ? Gone(squads, jet, team) : Home(jet)) && Now - from < (lost ? 10f : 60f);) { Keep(w, Now - from < 25f ? 1 : 2); yield return 0.25f; }
            Check(part + "-plane-after", lost ? Gone(squads, jet, team) : Home(jet), lost ? "the lost interceptor off the map" : "the interceptor back at its base",
                Show(jet) + ", its squadron " + (team.IsAlive() ? UfoProbe.Show(team) : "is gone") + ", after " + (Now - from).ToString("0") + " s");
            bool shot = end == AirCombatEnd.UfoDestroyed;
            Check(part + "-ufo-after", !shot || !Flying(ufo), "the UFO no longer in the air", (shot ? "shot down: " : "not shot down: ") + UfoProbe.Show(ufo));
        }

        private static string Far(Entity a, Entity b)
        {
            return a.IsAlive() && b.IsAlive() && a.HasPosition() && b.HasPosition()
                ? Vector3.Distance(a.Position().value, b.Position().value).ToString("0") + " apart" : "one of them gone";
        }

        private static bool Home(Entity jet)
        {
            return jet.IsAlive() && !jet.HasSquadron() && jet.IsInAircraftStateMachine(AircraftStateMachineComponent.States.Grounded)
                && (jet.Position().value - jet.HomeBase().Value.Position().value).sqrMagnitude < 1f;
        }

        /// <summary>The aircraft itself can stay, waiting at its base for the replacement the game sends.</summary>
        private static bool Gone(XenonautSquadronSystem squads, Entity jet, Entity team)
        {
            return !Flying(jet) && (!jet.IsAlive() || (!jet.HasSquadron() && !jet.IsInAircraftStateMachine(AircraftStateMachineComponent.States.Grounded)))
                && (!team.IsAlive() || !squads.GetSquadrons().Contains(team));
        }

        private static string Text(MonoBehaviour page, string field)
        {
            return Convert.ToString(Traverse.Create(page).Field(field).Property("text").GetValue());
        }

        /// <summary>The game's own words for an outcome, in the language it runs in.</summary>
        private static string Sentence(AirCombatEnd end)
        {
            return end == AirCombatEnd.UfoDestroyed ? (string)StrategyTranslation.RESULT_AIRCOMBAT_SUCCESS
                : end == AirCombatEnd.UfoVictory ? (string)StrategyTranslation.RESULT_AIRCOMBAT_FAILURE
                : end == AirCombatEnd.UfoEscaped ? (string)StrategyTranslation.RESULT_AIRCOMBAT_ESCAPED : "";
        }

        /// <summary>What a part left open when it ended early would spoil the next one.</summary>
        private static IEnumerator TidyUp(World w)
        {
            for (float from = Now; AirCombatProbe.Driver(w) != null && Now - from < 30f;)
            {
                World ac = AirCombatProbe.CombatWorld(w);
                Log.Info("airreal: a fight is still open, ending it");
                if (InState(w, ACStates.Combat)) { AirCombatProbe.Destroy(ac, ac.GetPlayer(Players.ALIEN)); }
                else if (InState(w, ACStates.Deploy)) { ac.HandleEvent(new ACChangeSpeedCommand(ACChangeSpeedCommand.Options.SpecifiedSpeed, 2)); }
                yield return 2f;
            }
            yield return Clock(w, 1, 1f); // closes every window, a result too
        }

        /// <summary>Host and guest compare their worlds. A second look counts too: it can catch a change on its way.</summary>
        private static IEnumerator Same()
        {
            string text = "no verdict";
            bool same = false;
            for (int look = 0; look < 2 && !same; look++)
            {
                if (look > 0) { yield return 6f; }
                for (float from = Now; (WorldHash.Busy || !SessionHost.HasGuest || MirrorState.HostJoinFreeze) && Now - from < 10f;) { yield return 0.2f; }
                int before = WorldHash.Verdicts;
                WorldHash.RequestNow(_runner, "airreal " + _part);
                for (float from = Now; WorldHash.Verdicts == before && Now - from < 25f;) { yield return 0.2f; }
                if (WorldHash.Verdicts == before) { text = "no verdict"; continue; }
                text = "different at seq=" + WorldHash.LastSeq;
                string found = "";
                same = WorldHash.LastMatch || (look > 0 && HostScript.Compare(out found));
                if (same)
                {
                    text = "seq=" + WorldHash.LastSeq + (WorldHash.LastMatch ? " equal" : " only known differences" + found)
                        + (look > 0 ? ", but not at the first look: see the MISMATCH above" : "");
                }
                else { text += found; Log.Info("airreal: " + _part + " " + text); }
            }
            Check(_part + "-same", same, "the same world on both sides", text);
        }

        // ------------------------------------------------------------------ the guest

        private static IEnumerator Guest()
        {
            yield return Need(() => MirrorState.Active && OnMap, 200f, "map", "the host's map on the guest");
            if (!_met) { yield return Finish(); yield break; }
            Ok("map", "watching the host's map");
            Tell("here");
            for (int n = 0; n < Plans.Length; n++)
            {
                while (!Told("begin-" + n) && !Told("done-host")) { ClosePopup(); yield return 0.2f; }
                if (!Told("begin-" + n)) { break; }
                _part = Read("begin-" + n);
                yield return Watch(n);
                NoFaults();
                Tell("seen-" + n);
            }
            _part = "script";
            yield return Finish();
        }

        private static float _popupAt;

        /// <summary>The picture is only drawn with nothing in front of it, so the guest closes its windows like any player.</summary>
        private static void ClosePopup()
        {
            World w = SaveReceiver.MirrorWorld;
            if (Now < _popupAt || w == null || w.Disposed || !MapClock.Shows(w, StrategyUIStates.Modal)) { return; }
            _popupAt = Now + 1f;
            Log.Info("airreal: the guest closes " + Open(w));
            w.HandleTrigger(StrategyUITriggers.Hide);
        }

        private static IEnumerator Watch(int n)
        {
            int frames = 0, drawn = 0, theirs = 0, ours = 0;
            string last = "", planes = "";
            var said = new List<string>();
            float over = 0f, from = Now;
            while (true)
            {
                // Every frame: an auto-resolve is told for less than a second.
                string text = AirCombatLink.GuestText(_runner);
                AirPicture pic = AirCombatLink.GuestPicture(_runner);
                if (text != null && text != last)
                {
                    said.Add(text);
                    Log.Info("airreal: the guest reads \"" + text + "\" panel=" + UI.CoopPanel.Phase);
                }
                last = text ?? "";
                if (pic != null)
                {
                    frames = Math.Max(frames, pic.Frames);
                    theirs = Math.Max(theirs, pic.Planes.Count(p => p.Alien && p.Known));
                    ours = Math.Max(ours, pic.Planes.Count(p => !p.Alien && p.Known));
                    if (AirCombatView.OnMap()) { drawn++; }
                    planes = string.Join(" ", pic.Planes.Select(p => p.Name + ":" + p.HitPoints + "/" + p.State).ToArray());
                }
                ClosePopup();
                if (over == 0f && Told("over-" + n)) { over = Now; }
                if (over == 0f && Told("done-host")) { break; } // the host is closing, and this game goes with it
                // The last word stays for a moment after the host has closed its window.
                if (over > 0f && ((text == null && pic == null) || Now - over > 5f)) { break; }
                yield return null;
            }
            string end = Told("over-" + n) ? Read("over-" + n) : "none";
            if (end == "none") { Log.Info("airreal: the host did not get through " + _part + ", nothing to check here"); yield break; }
            string all = "\"" + string.Join("\", \"", said.ToArray()) + "\"";
            string took = " in " + (Now - from).ToString("0") + " s";
            if (_part.StartsWith("auto", StringComparison.Ordinal))
            {
                string auto = new AirCombatStatusMsg { Phase = AirCombatPhase.AutoResolve }.Text;
                Check(_part + "-picture", said.Contains(auto) && frames == 0, "\"" + auto + "\" and no picture", all + " frames=" + frames);
            }
            else
            {
                Check(_part + "-picture", frames >= 5 && drawn > 0 && theirs > 0 && ours > 0, "a picture of both sides, shown on the map",
                    "frames=" + frames + took + ", on the map in " + drawn + " looks, interceptors=" + ours + " ufos=" + theirs + ", at the end [" + planes + "]");
            }
            Check(_part + "-gone", AirCombatLink.GuestPicture(_runner) == null && AirCombatLink.GuestText(_runner) == null, "picture and text gone after the fight",
                "picture=" + (AirCombatLink.GuestPicture(_runner) != null) + " text=\"" + AirCombatLink.GuestText(_runner) + "\" " + (Now - over).ToString("0.0") + " s after the host's window");
            string result = new AirCombatStatusMsg { Phase = AirCombatPhase.Result, End = (AirCombatEnd)Enum.Parse(typeof(AirCombatEnd), end) }.Text;
            Check(_part + "-text", said.Contains(result) && UI.CoopPanel.Phase == UI.PanelPhase.Live, "\"" + result + "\" on the guest's panel", all + " panel=" + UI.CoopPanel.Phase);
        }
    }
}
#endif
