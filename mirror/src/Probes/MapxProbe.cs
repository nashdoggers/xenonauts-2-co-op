#if X2COOP_PROBES
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Code.Screens.Common.Systems;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using Common.FSM.Events;
using Common.Scripts;
using Common.Systems;
using Common.Taxonomies;
using HarmonyLib;
using Strategy.Systems;
using UnityEngine;
using X2Coop.Battle;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Replication;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Common.Events;
using Xenonauts.Common.GameOvers;
using Xenonauts.Common.GameOvers.UI.Elements;
using Xenonauts.Common.UI.Components;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.MainMenu.UI;
using Xenonauts.MainMenu.UI.Elements;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.Utils;
using Xenonauts.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// Two hidden games play the campaign fixes of 0.2.0 that nobody had tried in the running game.
    /// Probe builds only. -x2coop.mapx=parts, the same on both sides, in the order they are played:
    ///   wait   the guest joins while the host is in a mission it may not watch, and waits at the main menu
    ///   quit   the host quits a battle to the main menu, then both host and join again
    ///   end    the campaign ends inside a battle, twice: the guest lets the end screen stand, then closes it
    ///   hour   on the map: a lost radar contact, an hour with aircraft in the air, aliens at a base
    /// wait, quit and end need -x2coop.battleWatch=1 and, on the host, -x2coop.groundTripMs=2000
    /// -x2coop.groundTripAlone=1 -x2coop.groundTripSpeed=3 (GroundTripProbe flies to the mission).
    /// hour needs -x2coop.guestAircraft=1 on the host and no ground trip.
    /// The two sides tell each other how far they are with small files next to the host and guest folders.
    ///
    /// Every check writes "mapx-NAME: ok ..." or "mapx-NAME: WRONG expected ... got ...", the last line of a
    /// side is "mapx: end ok=N wrong=N". A script that cannot go on says so as a WRONG and ends.
    ///
    /// What to take out of the mod to see a check fail:
    ///   1-continue, 1-load  SaveSuppress.LoadGameCommandPrefix: "|| Session.SessionClient.WaitingForCopy"
    ///   1-new               SaveSuppress.NewGameStartPrefix: the same words
    ///   1-map               SessionClient, HostLeftStrategy: "_resyncOnReturn = true" for a guest whose mode is Off
    ///   1-saves             SaveReceiver.FinishStream: write the copy below Saves instead of below x2coop
    ///   2-notice, 2-stopped BattleReturn.Tick: the GuestExit.Notice line, the SessionHost.RequestStop line
    ///   2-told              SessionHost.RequestStop: the SendNotice line (the guest then says the connection was lost)
    ///   2-menu, 2-clean     GuestExit.Tick: "SaveReceiver.ReleaseCopy()"
    ///   2-load              nothing of the mod: the host's own game opens the campaign again with the menu's Load
    ///   2-again             as 2-menu: the guest stays read-only and no map comes
    ///   3-base              PopupLink.HostSaw: the block for States.GeoBaseDefence
    ///   4-stands, 4-minute  GuestExit.HoldMs: "_ending != null ? EndingHoldMs :" (it then stands 6 s)
    ///   4-text              GuestExit.NoteReason: PopupLink.Ending
    ///   4-closes            GuestExit.ToMenu: the RequestMoveTo line
    ///   5-guest             EventGate: the HostOnly line for XenonautAircraftSystem.OnTargetUndetected
    ///   6-families          AircraftLink.Scan: RegisterFamily(new Family(...)) instead of FindOrRegisterFamily
    /// </summary>
    internal static class MapxProbe
    {
        private static readonly string[] Parts = (DebugSettings.Get("mapx") ?? string.Empty)
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        private static readonly bool IsHost = Environment.GetCommandLineArgs().Contains("-x2coop-host");

        /// <summary>The guest presses Join itself, once the host is where the script wants it.</summary>
        internal static bool HoldsJoin { get { return !IsHost && Parts.Any(p => p != "hour"); } }

        private static readonly Stack<IEnumerator> Running = new Stack<IEnumerator>();
        private static Runtime.Runner _runner;
        private static float _wakeAt;
        private static int _ok, _wrong;
        private static bool _began, _met, _abort, _finishing;
        private static string _dir, _battleSave, _mapSave, _before;

        private static float Now { get { return Time.realtimeSinceStartup; } }
        private static Common.Screens.ScreenManager<GameScreens> Screens
        {
            get { return XenonautsMain.Instance != null ? XenonautsMain.Instance.ScreenManager : null; }
        }

        internal static void Tick(Runtime.Runner runner)
        {
            if (Parts.Length == 0 || runner == null || runner.Transport == null || Now < _wakeAt) { return; }
            _runner = runner;
            try
            {
                if (!_began)
                {
                    if (Screens == null || Log.FilePath == null) { return; }
                    _began = true;
                    _dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), Path.Combine("..", "..")));
                    Log.Info("mapx: begin " + (IsHost ? "host" : "guest") + " parts=" + string.Join(",", Parts));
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
                Log.Exception("mapx", ex);
                Wrong("script", "no exception", ex.GetType().Name + " " + ex.Message);
                Running.Clear();
                if (_finishing) { return; }
                _abort = true;
                Running.Push(Finish());
            }
        }

        // ------------------------------------------------------------------ the log and the other side

        private static void Ok(string name, string text) { _ok++; Log.Info("mapx-" + name + ": ok " + text); }

        private static void Wrong(string name, string expected, string got)
        {
            _wrong++;
            Log.Warn("mapx-" + name + ": WRONG expected " + expected + " got " + got);
        }

        private static bool Check(string name, bool good, string expected, string got)
        {
            if (good) { Ok(name, got); } else { Wrong(name, expected, got); }
            return good;
        }

        /// <summary>Waits for something. _met says whether it came. Without a name only a miss is logged.</summary>
        private static IEnumerator Until(Func<bool> what, float seconds, string name, string expected, Func<string> got = null, bool quiet = false)
        {
            float from = Now;
            bool gone = false;
            while (!(_met = what()) && Now - from < seconds && !(gone = Told("stop-" + (IsHost ? "guest" : "host")))) { yield return 0.1f; }
            string now = got != null ? got() : State();
            string took = " after " + (Now - from).ToString("0.0") + " s";
            if (!_met) { Wrong(name, expected, (gone ? "the other side gave up, " : "nothing") + took + ", " + now); }
            else if (!quiet) { Ok(name, expected + took + ", " + now); }
            else { Log.Info("mapx: " + name + " there" + took); }
        }

        private static IEnumerator Need(Func<bool> what, float seconds, string name, string expected) { return Until(what, seconds, name, expected, null, true); }

        private static string State()
        {
            var sm = Screens;
            return "screen=" + sm.CurrentScreen + (sm.IsTransitioning ? " moving" : "") + " role=" + _runner.Transport.CurrentRole
                + (IsHost ? " guest=" + SessionHost.HasGuest + " freeze=" + MirrorState.HostJoinFreeze + " trip=" + GroundTripProbe.At
                    : " session=" + SessionClient.Status + " mode=" + MirrorState.Mode) + " text=\"" + (GuestExit.Text ?? "").Replace("\n", " / ") + "\"";
        }

        private static void Tell(string what, string text = "")
        {
            string path = Path.Combine(_dir, "mapx-" + what);
            File.WriteAllText(path + ".part", text);
            File.Delete(path);
            File.Move(path + ".part", path);
            Log.Info("mapx: tell " + what + (text.Length > 0 ? "=" + text : ""));
        }

        private static bool Told(string what) { return File.Exists(Path.Combine(_dir, "mapx-" + what)); }

        private static string Read(string what) { return File.ReadAllText(Path.Combine(_dir, "mapx-" + what)); }

        private static IEnumerator Hear(string what, float seconds) { return Need(() => Told(what), seconds, "hear-" + what, "the other side to get to " + what); }

        private static IEnumerator Finish()
        {
            _finishing = true;
            string me = IsHost ? "host" : "guest", other = IsHost ? "guest" : "host";
            if (_abort)
            {
                if (_wrong == 0) { Wrong("script", "all parts played", "an early end, " + State()); }
                Tell("stop-" + me);
            }
            Log.Info("mapx: end ok=" + _ok + " wrong=" + _wrong);
            Tell("done-" + me);
            if (!IsHost) { yield break; } // the host's end closes the run
            for (float from = Now; !Told("done-" + other) && Now - from < 30f;) { yield return 0.5f; }
            yield return 1f;
            Log.Info("mapx: closing the game");
            Application.Quit();
        }

        // ------------------------------------------------------------------ both sides

        private static bool At(GameScreens screen)
        {
            var sm = Screens;
            return sm != null && !sm.IsTransitioning && sm.CurrentScreen == screen;
        }

        private static bool OnMap { get { return At(GameScreens.Strategy) && ScreenGuard.IsOnStrategy && SafetyProbe.Geo() != default(DateTime); } }

        /// <summary>A button's method also wants to know about the click; it gets nothing for what is not given here.</summary>
        private static object Call(object on, string method, params object[] args)
        {
            if (on == null) { Wrong("press", "a page with " + method, "none on screen, " + State()); return null; }
            System.Reflection.MethodInfo m = AccessTools.Method(on.GetType(), method);
            Type[] wants = m.GetParameters().Select(p => p.ParameterType).ToArray();
            try { return m.Invoke(on, wants.Select((t, i) => i < args.Length ? args[i] : t.IsValueType ? Activator.CreateInstance(t) : null).ToArray()); }
            catch (System.Reflection.TargetInvocationException ex)
            {
                // The button threw, not the script: the parts after it are still worth playing.
                Log.Exception("mapx press " + method, ex);
                Wrong("press", method + " to work", ex.InnerException.GetType().Name + " " + ex.InnerException.Message);
                return null;
            }
        }

        private static void Panel(string button)
        {
            Log.Info("mapx: panel " + button);
            AccessTools.Method(typeof(UI.CoopPanel), button).Invoke(null, null);
        }

        private static Dictionary<string, DateTime> Saves() { return SafetyProbe.Files().ToDictionary(f => f, f => File.GetLastWriteTimeUtc(f)); }

        private static string NewSave(Dictionary<string, DateTime> old)
        {
            DateTime t;
            return Saves().Where(f => !old.TryGetValue(f.Key, out t) || t != f.Value).OrderByDescending(f => f.Value).Select(f => f.Key).FirstOrDefault();
        }

        // ------------------------------------------------------------------ the host

        private static IEnumerator Host()
        {
            WorldHash.PeerDumpDir = Path.Combine(_dir, Path.Combine("guest", "Logs"));
            yield return Need(() => OnMap, 120f, "map", "the host's campaign on the map");
            if (!_met) { _abort = true; yield return Finish(); yield break; }
            yield return 3f;
            World w = ScreenGuard.StrategyWorld;
            if (!UfoProbe.Bases(w).Any())
            {
                var sys = w.GetSystem<GeoBaseSystem>();
                Entity city = UfoProbe.Cities(w).First(c => !sys.CanBuildGeoBaseHere(c.Position().value, true).Failed);
                Log.Info("mapx: base " + UfoProbe.Show(sys.BuildGeoBase("Test Base", city.Position().value)));
            }
            GroundTripProbe.HoldAccept = Parts[0] == "wait";
            foreach (string part in Parts)
            {
                _abort = true; // until the part says it got through
                Log.Info("mapx: part " + part);
                yield return part == "wait" ? HostWait() : part == "quit" ? HostQuit() : part == "end" ? HostEnd() : HostHour();
                if (_abort) { break; }
            }
            yield return Finish();
        }

        // Under a name of its own: the game keeps one quick save, and the F5 in the battle would delete one made here.
        private static IEnumerator SaveMap()
        {
            yield return Need(() => GroundTripProbe.At != "wait" && OnMap, 90f, "trip", "the trip to begin");
            if (!_met) { yield break; }
            var old = Saves();
            float from = Now;
            while (NewSave(old) == null && Now - from < 12f)
            {
                var res = ScreenGuard.StrategyWorld.GetSystem<SaveGameSystem>().ProcessSaveGameRequest(SafetyProbe.Named("mapx"));
                yield return 1.5f;
                if (!OnMap) { break; }
                Log.Info("mapx: map save failed=" + res.Failed);
            }
            _mapSave = NewSave(old);
            Log.Info("mapx: map save is " + (_mapSave != null ? Path.GetFileName(_mapSave) : "missing"));
            _met = _mapSave != null;
            if (!_met) { Wrong("map-save", "a save on the map", "none, " + State()); }
        }

        /// <summary>The first time flown there, after that from the save of it. Ends in the host's own turn, held there.</summary>
        private static IEnumerator ToBattle()
        {
            if (_battleSave != null)
            {
                Load(_battleSave);
                yield return 2f;
                float from = Now;
                while (!(_met = OwnTurn()) && Now - from < 90f) { GroundTripProbe.Accept(); yield return 0.5f; }
                if (!_met) { Wrong("battle", "the saved battle in the host's turn", State()); }
                yield break;
            }
            if (_mapSave == null) { yield return SaveMap(); if (!_met) { yield break; } }
            yield return Need(() => GroundTripProbe.At == "battle" || GroundTripProbe.Stopped, 300f, "battle", "the mission to begin");
            GroundTripProbe.Parked = true;
            if (_met && GroundTripProbe.Stopped) { _met = false; Wrong("battle", "the mission to begin", "the trip stopped, " + State()); }
            if (!_met) { yield break; }
            var old = Saves();
            GroundTripProbe.Now().GetSystem<GroundCombatSaveGameSystem>().HandleSaveGameKeyboardShortcut(new Common.Input.KeyboardCodeStateReport(
                Vector2.zero, Common.Input.DataStructures.KeyState.Down, KeyCode.F5, Common.Input.DataStructures.Modifiers.None));
            yield return Need(() => NewSave(old) != null, 20f, "battle-save", "a quick save of the battle");
            if (!_met) { yield break; }
            yield return 1f;
            _battleSave = NewSave(old);
            _met = true;
        }

        private static bool OwnTurn()
        {
            if (!At(GameScreens.GroundCombat)) { return false; }
            World w = GroundTripProbe.Now();
            if (w == null || GroundTripProbe.Phase(w) == "-" || GroundTripProbe.Phase(w) == "?") { return false; }
            return w.GetSystem<GroundCombatLogicSystem>().IsInPhase(GCPhases.TURN_CONTROL)
                && w.GetSystem<GroundCombatUIStateSystem>().CanEndTurn(w, GroundTripProbe.Me(w));
        }

        // What the pause menu's or the main menu's Load comes down to. The game says nothing when the file is gone.
        private static void Load(string path)
        {
            Log.Info("mapx: load " + Path.GetFileName(path));
            if (!File.Exists(path)) { Wrong("load", "the save " + Path.GetFileName(path), "no such file, there are " + SafetyProbe.Tree()); }
            SaveGameSystem.LoadGame(new FileDescriptor(path, typeof(SaveGame)), false);
        }

        private static bool GuestReady { get { return SessionHost.HasGuest && !MirrorState.HostJoinFreeze; } }

        /// <summary>Both worlds must be the same. A first difference may still be on its way, so there is a second look.</summary>
        private static IEnumerator Same(string name)
        {
            string text = "no answer";
            bool same = false;
            for (int look = 0; look < 2 && !same; look++)
            {
                if (look > 0) { yield return 6f; }
                for (float from = Now; (WorldHash.Busy || !GuestReady) && Now - from < 10f;) { yield return 0.2f; }
                int before = WorldHash.Verdicts;
                WorldHash.RequestNow(_runner, "mapx");
                for (float from = Now; WorldHash.Verdicts == before && Now - from < 25f;) { yield return 0.2f; }
                if (WorldHash.Verdicts == before) { continue; }
                same = WorldHash.LastMatch || (look > 0 && HostScript.Compare(out text));
                if (same) { text = "seq=" + WorldHash.LastSeq + (WorldHash.LastMatch ? " equal" : " only known differences" + text); }
            }
            Check(name, same, "the same world on both sides", text);
        }

        // 1. The guest waits at its main menu while the host is in a mission it may not watch.
        private static IEnumerator HostWait()
        {
            yield return SaveMap();
            if (!_met) { yield break; }
            yield return Need(() => GroundTripProbe.Briefing || GroundTripProbe.At == "deploy" || GroundTripProbe.Stopped, 300f, "briefing", "the mission to load");
            if (_met && GroundTripProbe.Stopped) { _met = false; Wrong("briefing", "the mission to load", "the trip stopped, " + State()); }
            if (!_met) { yield break; }
            Tell("up-wait", _runner.Transport.LocalPort.ToString());
            yield return Until(() => SessionHost.HasGuest, 180f, "1-joined", "a guest during the mission");
            if (!_met) { yield break; }
            BattleSwitches.SetWatch(false); // the panel's tick box
            GroundTripProbe.HoldAccept = false;
            yield return ToBattle();
            if (!_met) { yield break; }
            Tell("fighting");
            yield return Hear("pressed", 150f);
            if (!_met) { yield break; }
            GroundTripProbe.Parked = false; // on to the abort and the results window
            yield return Need(() => GroundTripProbe.Stopped, 200f, "mission", "the mission to end");
            if (!_met) { yield break; }
            if (GroundTripProbe.At != "done") { Wrong("mission", "the host back on the map", State()); yield break; }
            yield return Hear("map", 100f);
            if (!_met) { yield break; }
            yield return Same("1-same");
            Tell("compared");
            _abort = false;
        }

        // 2. Out of a battle to the main menu, and then on again.
        private static IEnumerator HostQuit()
        {
            BattleSwitches.SetWatch(true);
            yield return ToBattle();
            if (!_met) { yield break; }
            Tell("up-quit", _runner.Transport.LocalPort.ToString());
            yield return Hear("watching-quit", 120f);
            if (!_met) { yield break; }
            yield return Need(() => GuestReady, 20f, "guest-ready", "the guest done loading");
            GuestExit.Reset(); // an older message must not count
            Log.Info("mapx: quit to the main menu, accepted=" + Screens.RequestMoveTo(GameScreens.MainMenu, null, true)); // the pause menu's Quit
            yield return Until(() => At(GameScreens.MainMenu) && (GuestExit.Text ?? "").StartsWith("Hosting has stopped", StringComparison.Ordinal),
                45f, "2-notice", "the notice that hosting has stopped");
            yield return Until(() => !SessionHost.HasGuest && _runner.Transport.CurrentRole == NetTransport.Role.None, 8f, "2-stopped", "no guest and no role");
            Tell("left-quit");
            yield return Hear("told-quit", 60f);
            if (!_met) { yield break; }
            GuestExit.Reset(); // OK on the notice
            yield return Menu();
            if (_met) { yield return PressLoad(_mapSave); }
            if (!Check("2-load", !At(GameScreens.MainMenu), "the main menu's Load to open the campaign", Path.GetFileName(_mapSave) + ", " + State())) { Load(_mapSave); }
            yield return 2f;
            yield return Need(() => OnMap, 90f, "reload", "the host's campaign on the map again");
            if (!_met) { yield break; }
            Panel("OnHostClicked");
            yield return Until(() => _runner.Transport.CurrentRole == NetTransport.Role.Host, 5f, "2-hosting", "hosting again");
            if (!_met) { yield break; }
            Tell("up-again", _runner.Transport.LocalPort.ToString());
            yield return Hear("again", 100f);
            if (!_met) { yield break; }
            yield return Same("2-same");
            _abort = false;
        }

        // 4. The campaign ends inside a battle the guest is watching.
        private static IEnumerator HostEnd()
        {
            for (int round = 1; round <= 2; round++)
            {
                yield return ToBattle();
                if (!_met) { yield break; }
                BattleSwitches.SetWatch(true);
                if (_runner.Transport.CurrentRole != NetTransport.Role.Host) { Panel("OnHostClicked"); yield return 1f; }
                Tell("up-end" + round, _runner.Transport.LocalPort.ToString());
                yield return Hear("watching-end" + round, 120f);
                if (!_met) { yield break; }
                yield return Need(() => GuestReady, 20f, "guest-ready", "the guest done loading");
                World w = GroundTripProbe.Now();
                var end = w.GetSystem<GroundCombatGameOverSystem>();
                Entity lost = end.GetGameOvers().FirstOrDefault(g => g.HasGameOverType() && !g.GameOverType().Is(GameOverType.Victory()));
                if (lost == null) { Wrong("4-lost", "a lost ending in the battle", "none of " + end.GetGameOvers().Count()); yield break; }
                w.HandleEvent(new StartGameOverCommand { GameOver = lost });
                yield return Until(() => end.StateMachine.State != GameOverUIState.Wait, 5f, "4-lost" + round, "the end of the campaign",
                    () => "\"" + (lost.HasName() ? lost.Name().value : "?") + "\"");
                if (!_met) { yield break; }
                for (float from = Now; !At(GameScreens.MainMenu) && Now - from < 60f;)
                {
                    yield return 2f;
                    if (At(GameScreens.GroundCombat))
                    {
                        Log.Info("mapx: pressed " + (PopupProbe.Press<GameOverMainElement>("OnShowCampaignStats")
                            ?? PopupProbe.Press<GameOverStatsElement>("OnNext") ?? PopupProbe.Press<GameOverCreditsElement>("OnBack") ?? "nothing"));
                    }
                }
                yield return Until(() => At(GameScreens.MainMenu) && _runner.Transport.CurrentRole == NetTransport.Role.None, 8f,
                    "4-stopped" + round, "the host at the main menu, no longer hosting");
                if (!_met) { yield break; }
                Tell("left-end" + round);
                yield return Hear("told-end" + round, 110f);
                if (!_met) { yield break; }
            }
            _abort = false;
        }

        private static List<int> Waypoints(World w) { return w.FindAllEntitiesMatching(StrategyAircraftArchetypes.Waypoint).Select(e => e.ID).ToList(); }

        private static List<Entity> Teams(World w) { return w.GetSystem<XenonautSquadronSystem>().GetSquadrons().Where(s => s.IsAlive()).ToList(); }

        private static HashSet<string> Families(World w) { return new HashSet<string>(w.FamilyManager.Families.Keys.Select(k => k.ToString())); }

        // 5, 6 and 3, with the guest on the map all the time. Each is played whatever became of the one before.
        private static IEnumerator HostHour()
        {
            HostScript.HoldGameOver();
            yield return Need(() => HostScript.Ready(_runner), 180f, "guest-ready", "a guest on the map");
            if (!_met) { yield break; }
            World w = ScreenGuard.StrategyWorld;
            yield return Clock(w, 1, 3f);
            yield return HostLost(w);
            if (Told("stop-guest")) { yield break; }
            yield return HostFlying(w);
            yield return HostAttack(w);
            _abort = !_met;
        }

        // 5. A fighter is on its way to a UFO, and the radar loses it.
        private static IEnumerator HostLost(World w)
        {
            UfoProbe.Spawn(w);
            yield return Clock(w, 1, 2f);
            Entity ufo = UfoProbe.Ufos(w).LastOrDefault();
            if (ufo == null) { Wrong("5-ufo", "a UFO on the map", "none"); Tell("lost", "none"); yield break; }
            var d = ufo.DetectionState();
            ufo.AddDetectionState(true, true, d.isSticky, d.isQuantum);
            yield return Clock(w, 1, 1f);
            UfoProbe.Launch(w, w.GetSystem<XenonautSquadronSystem>(), ufo);
            yield return Clock(w, 1, 1.5f);
            int before = Waypoints(w).Count;
            Log.Info("mapx: hunting " + UfoProbe.Show(ufo) + " with " + string.Join(" | ", Teams(w).Select(t => UfoProbe.Show(t)).ToArray()));
            if (Teams(w).Count == 0 || !ufo.IsAlive()) { Wrong("5-hunt", "a fighter after a UFO", "teams=" + Teams(w).Count + " ufo=" + ufo.IsAlive()); Tell("lost", "none"); yield break; }
            d = ufo.DetectionState();
            ufo.AddDetectionState(false, true, d.isSticky, d.isQuantum);
            yield return Until(() => Teams(w).Any(t => t.IsOnMission<PatrolMission>()) && Waypoints(w).Count > before, 6f, "5-host",
                "the host's game to order a patrol", () => "waypoints=" + before + " -> " + Waypoints(w).Count);
            bool patrol = _met;
            yield return 1f;
            Tell("lost", string.Join(",", Waypoints(w).Select(i => i.ToString()).ToArray()));
            yield return Hear("lost-seen", 40f);
            if (_met && patrol) { yield return Same("5-same"); }
        }

        // 6. An hour of the campaign, at least a minute of ours, with aircraft in the air.
        private static IEnumerator HostFlying(World w)
        {
            yield return Clock(w, 1, 5f);
            DateTime geo = SafetyProbe.Geo();
            HashSet<string> known = Families(w);
            float from = Now, looked = Now;
            int speed = 1, flying = 0, looks = 0;
            while ((Now - from < 60f || (SafetyProbe.Geo() - geo).TotalHours < 1) && Now - from < 110f)
            {
                yield return Clock(w, speed, 1f);
                looks++;
                if (Teams(w).Count > 0 || UfoProbe.Ufos(w).Any()) { flying++; }
                if (speed < 3 && Now - looked > 10f && (SafetyProbe.Geo() - geo).TotalHours < (Now - from) / 60f) { speed++; }
                if (Now - looked > 10f)
                {
                    looked = Now;
                    Log.Info("mapx: hour " + (SafetyProbe.Geo() - geo) + " after " + (Now - from).ToString("0") + " s speed=" + speed + " teams=" + Teams(w).Count
                        + " ufos=" + UfoProbe.Ufos(w).Count() + " families=" + w.FamilyManager.Count);
                }
            }
            TimeSpan passed = SafetyProbe.Geo() - geo;
            List<Family> added = w.FamilyManager.Families.Where(f => !known.Contains(f.Key.ToString())).Select(f => f.Value).ToList();
            int again = added.GroupBy(f => f.Matcher).Select(g => g.Count()).DefaultIfEmpty(0).Max();
            Check("6-hour", passed.TotalHours >= 1 && flying >= looks * 9 / 10, "an hour with aircraft in the air", passed + ", in the air in " + flying + " of " + looks + " looks");
            Check("6-list", w.FamilyManager.ContainsFamily("X2Coop aircraft targets"), "the mod's own family in the game's list",
                "families=" + known.Count + " -> " + w.FamilyManager.Count);
            // One a second would be sixty and more of the same. A window the game opens for the first time brings its own, each once.
            Check("6-families", again <= 5, "no family registered more than 5 times over in " + (Now - from).ToString("0") + " s",
                "new=" + added.Count + ", the same one " + again + " time(s) " + string.Join(" ", added.Take(6).Select(f => f.Name).ToArray()));
        }

        // 3. An alien ship lands at the base. Ends with _met: the guest has read about it.
        private static IEnumerator HostAttack(World w)
        {
            _met = false;
            var def = AssetReference.Asset<MissionDefinition>("retaliation/retaliation^destroyer_early.json", (Enum)GameScreens.Strategy).Get().Copy() as RetaliationMissionDefinition;
            if (def == null) { Wrong("3-attack", "the game's retaliation mission", "none"); Tell("attack"); Tell("no-report"); yield break; }
            var early = AccessTools.Property(typeof(MissionDefinition), "CreatePrerequisite"); // it asks for a later day
            early.SetValue(def, early.PropertyType.IsValueType ? Activator.CreateInstance(early.PropertyType) : null, null);
            Vector3 home = UfoProbe.Bases(w).Last().Position().value;
            Entity near = UfoProbe.Cities(w).OrderBy(c => (c.Position().value - home).sqrMagnitude).First();
            def.SpawnRule = global::Strategy.Data.MissionSpawnRule.TargetPosition(near.Position().value);
            w.QueueEvent(new CreateMissionRequest { AutoStart = true, DefinitionRef = def.AsReference<MissionDefinition>() });
            Tell("attack");
            float begun = Now;
            var ui = w.GetSystem<StrategyUISystem>();
            while (ui.StateMachine.State != StrategyUIStates.GeoBaseDefence && Now - begun < 90f)
            {
                Keep(w, 3); // closes what is open before the report, never the report: that ends the loop
                yield return 0.2f;
            }
            bool open = Check("3-attack", ui.StateMachine.State == StrategyUIStates.GeoBaseDefence, "the air defence report on the host",
                ui.StateMachine.State + " after " + (Now - begun).ToString("0") + " s");
            Tell(open ? "report" : "no-report");
            _met = false;
            if (open) { yield return Hear("report-seen", 120f); }
        }

        /// <summary>What the host's player does: hear people out, close every window, let the time run.</summary>
        private static void Keep(World w, int speed)
        {
            if (w.Disposed) { throw new InvalidOperationException("the map is gone"); }
            // While a conversation waits the game opens no other window at all. A new campaign starts with one.
            if (!GroundTripProbe.Talking(w)) { UfoProbe.KeepClockRunning(w, speed); }
        }

        private static IEnumerator Clock(World w, int speed, float seconds)
        {
            for (float from = Now; Now - from < seconds;)
            {
                Keep(w, speed);
                yield return 0.25f;
            }
        }

        // ------------------------------------------------------------------ the guest

        private static IEnumerator Guest()
        {
            if (HoldsJoin)
            {
                yield return Need(() => At(GameScreens.MainMenu) && SafetyProbe.Home(Screens), 90f, "menu", "the main menu");
                if (!_met) { _abort = true; yield return Finish(); yield break; }
            }
            _before = SafetyProbe.Tree();
            foreach (string part in Parts)
            {
                _abort = true;
                Log.Info("mapx: part " + part);
                yield return part == "wait" ? GuestWait() : part == "quit" ? GuestQuit() : part == "end" ? GuestEnd() : GuestHour();
                if (_abort) { break; }
            }
            yield return Finish();
        }

        // The panel's address field and its Join button.
        private static void Join(string port)
        {
            string at = System.Net.IPAddress.Loopback.ToString();
            Traverse.Create(typeof(UI.CoopPanel)).Field("_ipText").SetValue(port == Protocol.DefaultPort.ToString() ? at : at + ":" + port);
            Panel("OnJoinClicked");
        }

        private static IEnumerator Watch(string part)
        {
            yield return Hear("up-" + part, 420f);
            if (!_met) { yield break; }
            if (SessionClient.Status != "in-session") { Join(Read("up-" + part)); }
            yield return Need(() => MirrorState.Active && BattleMirror.Watching && !Screens.IsTransitioning, 110f, "watching", "the host's battle on the guest");
            if (!_met) { yield break; }
            yield return 2f;
            Tell("watching-" + part);
        }

        private static T Page<T>() where T : MonoBehaviour { return UnityEngine.Object.FindObjectsOfType<T>().FirstOrDefault(p => p.isActiveAndEnabled); }

        internal static LoadSaveGameRowController Row(string save)
        {
            return UnityEngine.Object.FindObjectsOfType<LoadSaveGameRowController>().FirstOrDefault(r => r.isActiveAndEnabled && r.Target != null
                && (save == null || string.Equals(Path.GetFullPath(r.Target.path), Path.GetFullPath(save), StringComparison.OrdinalIgnoreCase)));
        }

        private static IEnumerator Menu()
        {
            yield return Need(() => At(GameScreens.MainMenu) && SafetyProbe.Home(Screens), 60f, "menu", "the main menu with its buttons");
            if (_met) { yield return 1f; _met = true; }
        }

        /// <summary>Tells every question at the main menu to go on, until the game does or the mod says no.</summary>
        private static IEnumerator Answers(float seconds)
        {
            for (float from = Now; Now - from < seconds;)
            {
                if (GuestExit.Text != null || !At(GameScreens.MainMenu) || Page<global::MainMenu.UI.Elements.CutsceneIntroElement>() != null) { yield break; }
                World w = GroundTripProbe.Now();
                DialogSystem box = w != null && !w.Disposed ? w.GetSystem<DialogSystem>() : null;
                if (box != null && box.Active)
                {
                    var open = (IList)AccessTools.Field(typeof(DialogSystem), "_controllerStack").GetValue(box);
                    var top = (IDialogBoxResolver)open[open.Count - 1];
                    string title = Convert.ToString(Traverse.Create(top).Property("Target").Field("title").GetValue());
                    // Three answers: quit the game, "continue anyway", cancel. Two for a new player: play the tutorial, or skip it.
                    Taxonomy anyway = DialogSystem.OPTION + (Taxonomy)"1";
                    Taxonomy say = top.CanResolve(anyway) ? anyway : title == (string)StrategyTranslation.NEW_GAME_TUTORIAL ? DialogSystem.CANCEL : DialogSystem.ACCEPT;
                    Log.Info("mapx: asked \"" + title + "\", says " + say + " taken=" + top.Resolve(say));
                }
                yield return 0.5f;
            }
        }

        /// <summary>Load Game, a click on a save (any one for null), Load.</summary>
        private static IEnumerator PressLoad(string save)
        {
            Call(Page<MainMenuElement>(), "OnLoadGame");
            yield return Need(() => Page<MainMenuLoadMenuElement>() != null && Row(save) != null, 15f, "load-page", "the list of saves" + (save != null ? " with " + Path.GetFileName(save) : ""));
            if (!_met) { yield break; }
            yield return 1f;
            var list = Page<MainMenuLoadMenuElement>();
            LoadSaveGameRowController row = Row(save);
            Log.Info("mapx: load " + Path.GetFileName(row.Target.path) + " with the menu");
            Call(list, "SetSelectedSaveGameRow", row); // a click on it
            yield return 1.5f;
            Call(list, "OnLoad");
            yield return Answers(6f);
        }

        /// <summary>New Game and Start, without the tutorial.</summary>
        private static IEnumerator PressNewGame()
        {
            Call(Page<MainMenuElement>(), "OnNewGame");
            yield return Need(() => Page<NewGameParametersElement>() != null, 15f, "new-game-page", "the page for a new campaign");
            if (!_met) { yield break; }
            yield return 1f;
            Traverse.Create(Page<NewGameParametersElement>()).Field("tutorialToggle").Property("isOn").SetValue(false);
            Log.Info("mapx: start a new game");
            Call(Page<NewGameParametersElement>(), "OnStartNewGameClicked");
            yield return Answers(12f);
        }

        private static IEnumerator OwnCampaign()
        {
            yield return PressNewGame();
            if (!_met) { yield break; }
            for (float from = Now; At(GameScreens.MainMenu) && Now - from < 20f;)
            {
                var intro = Page<global::MainMenu.UI.Elements.CutsceneIntroElement>();
                if (intro != null) // any key skips it, to this call
                {
                    var with = (NewGameParameters)Traverse.Create(intro).Property("Params").Property("NewGameParameters").GetValue();
                    if (with == null) { Wrong("intro", "the new campaign's settings", "none"); _met = false; yield break; }
                    Screens.RequestMoveTo(GameScreens.Strategy, with, true);
                }
                yield return 0.5f;
            }
            yield return Until(() => OnMap, 90f, "1-own", "the guest's own new campaign, opened with the menu's buttons");
            if (!_met) { yield break; }
            yield return 4f;
            var old = Saves();
            SafetyProbe.Key(KeyCode.F5);
            ScreenGuard.StrategyWorld.GetSystem<SaveGameSystem>().RequestAutoSave(StrategyConstants.SaveGameGroups.AUTO_USER, false, false);
            yield return Need(() => NewSave(old) != null, 15f, "own-save", "a save of the guest's own");
            if (!_met) { yield break; }
            yield return 2f;
            Screens.RequestMoveTo(GameScreens.MainMenu, null, true);
            yield return 1f;
            yield return Menu();
        }

        /// <summary>At the main menu, in the session, no campaign open. While that holds, the next button can be tried too.</summary>
        private static bool StillWaits
        {
            get { return At(GameScreens.MainMenu) && ScreenGuard.StrategyWorld == null && SessionClient.Status == "in-session"; }
        }

        private static IEnumerator Refused(string name)
        {
            for (float from = Now; GuestExit.Text == null && At(GameScreens.MainMenu) && Now - from < 4f;) { yield return null; }
            string said = GuestExit.Text;
            yield return 1.5f;
            Check(name, said != null && said.StartsWith("You are still in a co-op session.", StringComparison.Ordinal) && StillWaits,
                "to stay at the menu with \"You are still in a co-op session.\"", "said \"" + (said ?? "nothing") + "\", " + State());
        }

        // 1. Every way to a campaign of its own is closed while the guest waits for the map.
        private static IEnumerator GuestWait()
        {
            yield return OwnCampaign();
            if (!_met) { yield break; }
            _before = SafetyProbe.Tree();
            Log.Info("mapx: the guest's saves [" + _before + "]");
            yield return Hear("up-wait", 420f);
            if (!_met) { yield break; }
            Join(Read("up-wait"));
            yield return Until(() => SessionClient.Status == "in-session", 30f, "1-session", "in a session with a host who is in a mission");
            if (!_met) { yield break; }
            yield return Hear("fighting", 120f);
            if (!_met) { yield break; }
            Check("1-waiting", MirrorState.Mode == MirrorMode.Off && At(GameScreens.MainMenu), "the guest at its main menu without a copy", State());
            yield return Menu();
            if (!_met) { yield break; }

            GuestExit.Reset();
            Log.Info("mapx: Continue would open " + SafetyProbe.Continue());
            Call(Page<MainMenuElement>(), "OnContinueGame");
            yield return Refused("1-continue");
            if (!StillWaits) { yield break; }

            GuestExit.Reset();
            yield return PressLoad(null);
            if (_met) { yield return Refused("1-load"); }
            if (!StillWaits) { yield break; }
            AccessTools.Method(Screens.GetScreen(GameScreens.MainMenu).GetType(), "MoveUIToHomeState").Invoke(Screens.GetScreen(GameScreens.MainMenu), null);
            yield return 1f;
            yield return Menu();
            if (!_met) { yield break; }

            GuestExit.Reset();
            yield return PressNewGame();
            if (_met) { yield return Refused("1-new"); }
            if (!StillWaits) { yield break; }
            Tell("pressed");

            yield return Until(() => MirrorState.Active && OnMap, 300f, "1-map", "the host's map after the mission");
            if (!_met) { yield break; }
            yield return 3f;
            Tell("map");
            yield return Hear("compared", 100f);
            if (!_met) { yield break; }
            Check("1-saves", SafetyProbe.Tree() == _before, "the saves of before [" + _before + "]", "[" + SafetyProbe.Tree() + "]");
            _abort = false;
        }

        // 2. The host is gone from a battle; later it hosts again.
        private static IEnumerator GuestQuit()
        {
            yield return Watch("quit");
            if (!_met) { yield break; }
            yield return Hear("left-quit", 90f);
            if (!_met) { yield break; }
            yield return Until(() => (GuestExit.Text ?? "").StartsWith("The host ended the co-op session.", StringComparison.Ordinal), 10f,
                "2-told", "the message that the host ended it");
            yield return Until(() => MirrorState.Mode == MirrorMode.Off && At(GameScreens.MainMenu), 40f, "2-menu", "the guest at its main menu");
            if (!_met) { yield break; }
            yield return Menu();
            if (!_met) { yield break; }
            Check("2-clean", SafetyProbe.Tree() == _before && SafetyProbe.Scratch() == "scratch=[]" && ScreenGuard.StrategyWorld == null,
                "the guest's saves as before and no copy left", "saves " + (SafetyProbe.Tree() == _before ? "as before " : "changed ") + SafetyProbe.Scratch());
            Tell("told-quit");
            yield return Hear("up-again", 160f);
            if (!_met) { yield break; }
            Join(Read("up-again"));
            yield return Until(() => MirrorState.Active && OnMap, 90f, "2-again", "the host's map after joining again");
            if (!_met) { yield break; }
            yield return 3f;
            Tell("again");
            _abort = false;
        }

        // 4. The host's campaign is lost while the guest watches the battle.
        private static IEnumerator GuestEnd()
        {
            for (int round = 1; round <= 2; round++)
            {
                yield return Watch("end" + round);
                if (!_met) { yield break; }
                yield return Until(() => PopupLink.Ending != null || MirrorState.Mode == MirrorMode.Ended, 40f, "4-told" + round, "word that the campaign is lost",
                    () => "ending=\"" + PopupLink.Ending + "\" box=\"" + (PopupLink.BoxText ?? "").Replace("\n", " / ") + "\"");
                if (!_met) { yield break; }
                yield return Need(() => MirrorState.Mode == MirrorMode.Ended, 90f, "host-left", "the host to leave");
                if (!_met) { yield break; }
                float from = Now;
                string text = GuestExit.Text ?? "";
                Check("4-text" + round, text.Contains("The campaign is lost."), "the lost campaign on the guest's screen", "\"" + text.Replace("\n", " / ") + "\"");
                float stand = round == 1 ? 50f : 10f;
                while (Now - from < stand && MirrorState.Mode == MirrorMode.Ended && (GuestExit.Text ?? "").Contains("The campaign is lost.")
                    && !At(GameScreens.MainMenu)) { yield return 0.2f; }
                Check("4-stands" + round, Now - from >= stand, "the end screen for at least " + stand + " s", "it stood " + (Now - from).ToString("0.0") + " s, " + State());
                if (round == 2)
                {
                    from = Now;
                    Log.Info("mapx: the guest presses Main menu now");
                    AccessTools.Method(typeof(GuestExit), "ToMenu").Invoke(null, new object[] { Screens }); // the button's call
                }
                yield return Need(() => MirrorState.Mode == MirrorMode.Off && At(GameScreens.MainMenu), 45f, "4-menu", "the guest's main menu");
                float took = Now - from;
                if (round == 1) { Check("4-minute", _met && took >= 55f && took <= 85f, "the main menu after about a minute", took.ToString("0.0") + " s"); }
                else { Check("4-closes", _met && took <= 20f, "the main menu right after the button", took.ToString("0.0") + " s"); }
                if (!_met) { yield break; }
                yield return Menu();
                Check("4-clean" + round, SafetyProbe.Tree() == _before && SafetyProbe.Scratch() == "scratch=[]", "the guest's saves as before and no copy left",
                    "saves " + (SafetyProbe.Tree() == _before ? "as before " : "changed ") + SafetyProbe.Scratch());
                Tell("told-end" + round);
            }
            _abort = false;
        }

        // 5 and 3, seen from the guest.
        private static IEnumerator GuestHour()
        {
            yield return Hear("lost", 300f);
            if (!_met) { yield break; }
            World w = ScreenGuard.StrategyWorld;
            string lost = Read("lost");
            if (lost != "none") // else the host has said what went wrong
            {
                int hosts = lost.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Length;
                yield return 4f; // time for an order of the guest's own to show, and for the host's to arrive
                List<int> all = Waypoints(w);
                int own = all.Count(id => StateApplier.Map.IsLocal(id));
                Check("5-guest", hosts > 0 && own == 0 && all.Count == hosts, hosts + " waypoints, all of them the host's", all.Count + " waypoints, " + own + " of the guest's own");
            }
            Tell("lost-seen");
            yield return Hear("attack", 240f);
            if (!_met) { yield break; }
            // The message waits its turn behind what is open here already, so the guest closes that, one window after the other.
            bool here;
            float from = Now;
            while (!(here = PopupTitle().StartsWith("Aliens at one of your bases", StringComparison.Ordinal)) && Now - from < 110f && !Told("no-report") && !Told("stop-host"))
            {
                w = ScreenGuard.StrategyWorld;
                StrategyUIStates open = w != null ? GuestScreens.Current(w.GetSystem<StrategyUISystem>()) : StrategyUIStates.GeoscapeMain;
                if (open != StrategyUIStates.GeoscapeMain)
                {
                    Log.Info("mapx: the guest closes " + open + " \"" + PopupTitle() + "\"");
                    w.QueueTrigger(StrategyUITriggers.Hide);
                }
                yield return 0.5f;
            }
            Check("3-base", here, "the message about the base", "\"" + PopupTitle() + "\" after " + (Now - from).ToString("0.0") + " s, " + State());
            yield return Hear("report", 120f);
            if (!_met) { yield break; }
            Tell("report-seen");
            _abort = false;
        }

        private static string PopupTitle()
        {
            object open = Traverse.Create(typeof(PopupLink)).Field("_open").GetValue();
            World w = ScreenGuard.StrategyWorld;
            if (open == null || w == null || GuestScreens.Current(w.GetSystem<StrategyUISystem>()) != StrategyUIStates.Generic) { return ""; }
            return Convert.ToString(Traverse.Create(open).Property("Title").GetValue() ?? Traverse.Create(open).Field("Title").GetValue());
        }
    }
}
#endif
