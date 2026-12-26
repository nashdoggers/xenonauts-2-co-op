#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Artitas;
using Code.Screens.Common.Systems;
using Common;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using FlyingWormConsole3.LiteNetLib;
using HarmonyLib;
using UnityEngine;
using Xenonauts;
using Xenonauts.Common.Events;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components.MainBase;
using Xenonauts.Strategy.Systems;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Probes
{
    /// <summary>
    /// Scripted save-safety checks (-x2coop.safety=1), logged as "safety: OK/FAIL ...".
    ///   guest: seeds saves of its own (-x2coop.safetySeed=campaign folder) under the host's campaign name,
    ///     presses every save, load and new-game path in each state, ends the session after
    ///     -x2coop.guestStopMs (or waits for the host to), checks the menu, then plays a new solo
    ///     campaign: F5, autosave, F9, quit, Continue.
    ///   host: F5, a named save and an autosave with a guest joined, then reads them back.
    ///     -x2coop.hostVanishMs drops the socket without a goodbye.
    ///   Without -x2coop.safetySolo=1 (both sides): several sessions in one run instead, each ended
    ///     another way, in the order of -x2coop.safetyCycle (see _round).
    /// </summary>
    internal static class SafetyProbe
    {
        private static int _step;
        private static float _next, _stopAt, _vanishAt;
        private static string _seed, _before, _solo;
        private static List<FileStream> _locks;
        private static DateTime _geo;
        private static bool _endedChecked, _mirrorChecked;
        private static MirrorMode _last;

        private static bool On { get { return DebugSettings.GetInt("safety", 0) != 0; } }

        internal static void MaybeFailWrite(string path)
        {
            if (!Cycling || _round != (IsHost ? 5 : 6)) { return; }
            File.WriteAllText(path, "{ half a file");
            Log.Info("safety: failing the write");
            throw new IOException("There is not enough space on the disk (probe)");
        }

        /// <summary>Copies that a killed process left behind; the startup cleanup has to take them.</summary>
        internal static void FakeLeftovers()
        {
            if (!On || !Cycling) { return; }
            foreach (string d in new[] { Path.Combine(Constants.Folders.Save(), "x2coop_guest"),
                Path.Combine(Constants.Folders.Local(), "x2coop", "guest"), Path.Combine(Constants.Folders.Local(), "x2coop", "tmp") })
            {
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "left over-1.json"), "{}");
            }
            Log.Info("safety: before startup cleanup saves=" + Files().Count + " " + Scratch());
        }

        private static bool Cycling { get { return DebugSettings.GetInt("safetySolo", 0) == 0; } }
        private static string Order { get { return DebugSettings.Get("safetyCycle") ?? "3456127"; } }
        private static void NextRound() { _round = _turn < Order.Length ? Order[_turn++] - '0' : 99; }
        private static bool IsHost { get { return Environment.GetCommandLineArgs().Contains("-x2coop-host"); } }

        // 1 stop while receiving, 2 stop while loading, 3 host ends, 4 host vanishes, 5 host cannot
        // write, 6 guest cannot write, 7 host vanishes and the guest rejoins before the menu.
        private static int _round, _turn, _seeds;
        private static float _roundEnd, _act;
        private static bool _joined, _pressed, _pressedEnded, _rejoined;

        private static void CycleGuest(Runner runner, MirrorMode mode, Common.Screens.ScreenManager<GameScreens> sm)
        {
            float now = Time.realtimeSinceStartup;
            bool settled = !sm.IsTransitioning && sm.CurrentScreen == GameScreens.MainMenu;
            if (_round == 0)
            {
                Check("startup removed leftovers " + Scratch(), Scratch() == "scratch=[]" && Files().Count == _seeds);
                NextRound(); _roundEnd = now + 150f;
            }
            if (_round > 7) { return; }
            if (SessionClient.Status == "in-session") { _joined = true; }
            if (now > _roundEnd)
            {
                Check("round " + _round + " finished in time, mode=" + mode, false);
                _round = 99;
                return;
            }
            if ((_round == 1 && (mode == MirrorMode.Receiving || mode == MirrorMode.Active)) || (_round == 2 && mode == MirrorMode.PendingActivate)
                || (_act > 0f && now >= _act))
            {
                _act = -1f;
                Log.Info("safety: round " + _round + " guest presses Stop in " + mode + ", text=\"" + (GuestExit.Text ?? "") + "\"");
                runner.Transport.Stop();
                return;
            }
            if (_round == 6 && mode == MirrorMode.Detached && _act == 0f) { _act = now + 8f; }
            if (mode == MirrorMode.Active && !_pressed && !sm.IsTransitioning) { _pressed = true; PressEverything("round " + _round + " mirror"); }
            if (mode == MirrorMode.Ended && !_pressedEnded && !sm.IsTransitioning && ScreenGuard.StrategyWorld != null
                && Geo() != default(DateTime) && _round != 2)
            {
                if (_geo == default(DateTime)) { _geo = Geo(); _next = now + 3f; return; }
                if (now < _next) { return; }
                _pressedEnded = true;
                PressEverything("ended");
                if (_round == 7) { runner.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort)); }
            }
            if (_round == 7 && _pressedEnded && !_rejoined && mode == MirrorMode.Active)
            {
                _rejoined = true;
                Check("round 7: rejoined from the held view", true);
                _act = now + 3f;
            }
            if (!_joined || mode != MirrorMode.Off || !settled || SessionClient.Status == "in-session" || !Home(sm)) { return; }
            Check("round " + _round + ": at the menu, world=" + (ScreenGuard.StrategyWorld == null ? "none" : "open")
                + ", saves unchanged, " + Scratch() + ", Continue=" + Continue(),
                ScreenGuard.StrategyWorld == null && Tree() == _before && Scratch() == "scratch=[]");
            Log.Info("safety: round " + _round + " message \"" + (GuestExit.Text ?? "") + "\"");
            NextRound();
            _joined = _pressed = _pressedEnded = false;
            _act = 0f;
            _geo = default(DateTime);
            _roundEnd = now + 150f;
            if (_round > 7) { Check("CYCLE DONE", true); return; }
            _dialAt = now + 4f;
        }

        private static float _dialAt;

        private static void CycleHost(Runner runner)
        {
            float now = Time.realtimeSinceStartup;
            bool has = SessionHost.HasGuest;
            if (has && !_joined) { NextRound(); Log.Info("safety: host round " + _round); }
            _joined = has;
            bool ready = has && !MirrorState.HostJoinFreeze && Replication.DeltaSender.PosSent > 0;
            if (_act == 0f && ready && (_round == 3 || _round == 4 || _round == 7) && !_pressed) { _act = now + 7f; _pressed = true; }
            if (_act > 0f && now >= _act)
            {
                _act = 0f;
                if (_round == 3) { SessionHost.RequestStop(); }
                else
                {
                    Log.Info("safety: host vanishes without a goodbye");
                    ((NetManager)AccessTools.Field(typeof(NetTransport), "_manager").GetValue(runner.Transport)).Stop(false);
                    runner.Transport.Stop();
                    SessionHost.DropStalledGuest("probe"); // frees the slot; there is no link left to tell the guest
                }
                _dialAt = now + 4f;
            }
            if (!has && _act == 0f && _pressed && _dialAt < now)
            {
                _pressed = false;
                runner.Transport.StartHost(DebugSettings.GetInt("port", Protocol.DefaultPort));
            }
        }

        internal static void Tick(Runner runner)
        {
            if (!On || runner == null || runner.Transport == null) { return; }
            try
            {
                if (Environment.GetCommandLineArgs().Contains("-x2coop-host")) { Host(runner); }
                else { Guest(runner); }
            }
            catch (Exception ex)
            {
                Log.Exception("safety step " + _step, ex);
                Check("step " + _step + " threw", false);
                _step = 99;
            }
        }

        private static void Check(string what, bool ok) { Log.Info("safety: " + (ok ? "OK   " : "FAIL ") + what); }

        private static bool Wait(float seconds)
        {
            if (Time.realtimeSinceStartup < _next) { return true; }
            _next = Time.realtimeSinceStartup + seconds;
            return false;
        }

        // ---------------------------------------------------------------- guest

        private static void Guest(Runner runner)
        {
            var sm = XenonautsMain.Instance != null ? XenonautsMain.Instance.ScreenManager : null;
            if (sm == null) { return; }
            if (_seed == null)
            {
                string from = DebugSettings.Get("safetySeed");
                if (!string.IsNullOrEmpty(from))
                {
                    from = Path.GetFullPath(from);
                    foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                    {
                        string to = PathOf(Path.GetFileName(from), f.Substring(from.Length).TrimStart('\\', '/'));
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(f, to, true);
                    }
                }
                _seed = Files().FirstOrDefault() ?? PathOf("none.json");
                _seeds = Files().Count;
                _before = Tree();
                Log.Info("safety: guest starts with [" + _before + "] " + Scratch());
            }
            MirrorMode mode = MirrorState.Mode;
            if (mode != _last)
            {
                Log.Info("safety: mode " + _last + " -> " + mode + " screen=" + sm.CurrentScreen
                    + " text=\"" + (GuestExit.Text ?? "") + "\" " + Scratch());
                _last = mode;
                _next = Time.realtimeSinceStartup + 2f;
                if (mode == MirrorMode.Active && _stopAt == 0f)
                {
                    int ms = DebugSettings.GetInt("guestStopMs", 0);
                    if (ms > 0) { _stopAt = Time.realtimeSinceStartup + ms / 1000f; }
                }
                // -x2coop.guestStopIn=Receiving|PendingActivate ends the session inside that state.
                if (DebugSettings.Get("guestStopIn") == mode.ToString()) { _stopAt = Time.realtimeSinceStartup; }
            }
            if (_stopAt > 0f && Time.realtimeSinceStartup >= _stopAt)
            {
                _stopAt = -1f;
                Log.Info("safety: guest presses Stop in mode " + mode);
                runner.Transport.Stop(); // the panel's Stop button does this
                return;
            }
            if (Cycling)
            {
                if (_dialAt > 0f && Time.realtimeSinceStartup >= _dialAt)
                {
                    _dialAt = 0f;
                    Log.Info("safety: round " + _round + " guest joins");
                    runner.Transport.Stop();
                    runner.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort));
                }
                CycleGuest(runner, mode, sm);
                return;
            }
            switch (_step)
            {
                case 0:
                    if (mode == MirrorMode.Active && !_mirrorChecked && !Wait(2f))
                    {
                        _mirrorChecked = true;
                        PressEverything("mirror");
                    }
                    if (mode == MirrorMode.Ended && !_endedChecked && !sm.IsTransitioning && !Wait(1f))
                    {
                        _endedChecked = true;
                        _geo = Geo();
                        PressEverything("ended");
                    }
                    if (mode == MirrorMode.Off && _last == MirrorMode.Off && Joined(runner) && !sm.IsTransitioning && !Wait(1f))
                    {
                        _step = 1;
                    }
                    return;
                case 1:
                    if (!Home(sm)) { return; }
                    Check("session over at the main menu, screen=" + sm.CurrentScreen, sm.CurrentScreen == GameScreens.MainMenu);
                    Check("no strategy world left", ScreenGuard.StrategyWorld == null);
                    Check("guest's own saves untouched", Tree() == _before);
                    Check("no copy of the host's campaign on disk " + Scratch(), Scratch() == "scratch=[]");
                    Log.Info("safety: message \"" + (GuestExit.Text ?? "") + "\"");
                    Log.Info("safety: Continue would open " + Continue());
                    var p = NewGameParameters.Prototypes.NewGame("Solo After", XenonautsConstants.DifficultyConfigs.DEFAULT,
                        false, false, false, false, false);
                    Check("new solo campaign accepted", sm.RequestMoveTo(GameScreens.Strategy, p, true));
                    _next = Time.realtimeSinceStartup + 90f;
                    _step = 2;
                    return;
                case 2:
                    if (!Settled(sm, "solo campaign opened")) { return; }
                    World w = ScreenGuard.StrategyWorld;
                    _geo = Geo();
                    w.HandleEvent(TimeControlCommand.Resume(forceResume: true));
                    w.HandleEvent(TimeControlCommand.SetSpeedTo(2));
                    _next = Time.realtimeSinceStartup + 5f;
                    _step = 3;
                    return;
                case 3:
                    if (Wait(6f)) { return; }
                    Check("solo clock runs " + _geo.ToString("s") + " -> " + Geo().ToString("s"), Geo() > _geo);
                    ScreenGuard.StrategyWorld.HandleEvent(TimeControlCommand.SetSpeedTo(0));
                    Key(KeyCode.F5);
                    ScreenGuard.StrategyWorld.GetSystem<SaveGameSystem>()
                        .RequestAutoSave(StrategyConstants.SaveGameGroups.AUTO_USER, false, false);
                    _step = 4;
                    return;
                case 4:
                    if (Wait(1f)) { return; }
                    _solo = Tree();
                    Check("solo F5 and autosave wrote files [" + _solo + "]", Files().Count(f => f.Contains("solo_after")) >= 2);
                    Check("guest's own save still untouched", _before.Length == 0 || _solo.Contains(_before));
                    _geo = Geo();
                    _next = 0f;
                    var old = ScreenGuard.StrategyWorld;
                    Key(KeyCode.F9);
                    Check("F9 starts a load", sm.IsTransitioning);
                    _next = Time.realtimeSinceStartup + 90f;
                    _step = 5;
                    return;
                case 5:
                    if (!Settled(sm, "F9 loaded the quicksave")) { return; }
                    Check("same date after F9 " + Geo().ToString("s"), Math.Abs((Geo() - _geo).TotalHours) < 24);
                    Check("back to the menu accepted", sm.RequestMoveTo(GameScreens.MainMenu, null, true));
                    _next = Time.realtimeSinceStartup + 60f;
                    _step = 6;
                    return;
                case 6:
                    if (sm.IsTransitioning || sm.CurrentScreen != GameScreens.MainMenu)
                    {
                        if (!Wait(60f)) { Check("menu reached after solo play", false); _step = 99; }
                        return;
                    }
                    if (!Home(sm)) { return; }
                    string c = Continue();
                    Check("Continue opens the solo campaign: " + c, c.Contains("solo_after"));
                    var el = UnityEngine.Object.FindObjectOfType<Xenonauts.MainMenu.UI.MainMenuElement>();
                    AccessTools.Method(el.GetType(), "OnContinueGame").Invoke(el, null);
                    _next = Time.realtimeSinceStartup + 90f;
                    _step = 7;
                    return;
                case 7:
                    if (!Settled(sm, "Continue opened it")) { return; }
                    // A join from inside the guest's own campaign must be refused.
                    runner.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort));
                    _next = Time.realtimeSinceStartup + 4f;
                    _step = 8;
                    return;
                case 8:
                    if (Wait(4f)) { return; }
                    Check("join from an own campaign refused: \"" + (GuestExit.Text ?? "") + "\"",
                        mode == MirrorMode.Off && SessionClient.Status == "idle" && ScreenGuard.StrategyWorld != null && !sm.IsTransitioning);
                    runner.Transport.Stop();
                    sm.RequestMoveTo(GameScreens.MainMenu, null, true);
                    _next = Time.realtimeSinceStartup + 60f;
                    _step = 9;
                    return;
                case 9:
                    if (sm.IsTransitioning || sm.CurrentScreen != GameScreens.MainMenu) { return; }
                    _before = Tree();
                    runner.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort));
                    _next = Time.realtimeSinceStartup + 60f;
                    _step = 10;
                    return;
                case 10:
                    if (mode != MirrorMode.Active)
                    {
                        if (!Wait(60f)) { Check("second join after solo play", false); _step = 99; }
                        return;
                    }
                    Check("second join after solo play", true);
                    PressEverything("second mirror");
                    _stopAt = Time.realtimeSinceStartup + 2f;
                    _next = Time.realtimeSinceStartup + 40f;
                    _step = 11;
                    return;
                case 11:
                    if (mode != MirrorMode.Off || sm.IsTransitioning)
                    {
                        if (!Wait(40f)) { Check("second session closed", false); _step = 99; }
                        return;
                    }
                    Check("second session closed, screen=" + sm.CurrentScreen + ", saves unchanged",
                        sm.CurrentScreen == GameScreens.MainMenu && Tree() == _before);
                    _step = 98;
                    return;
                case 98:
                    Check("DONE, disk [" + Tree() + "] " + Scratch(), true);
                    _step = 99;
                    return;
            }
        }

        private static bool _wasIn;

        private static bool Joined(Runner runner)
        {
            if (SessionClient.Status == "in-session") { _wasIn = true; return false; }
            return _wasIn;
        }

        /// <summary>True when a strategy world is up and populated; fails the run after the deadline.</summary>
        private static bool Settled(Common.Screens.ScreenManager<GameScreens> sm, string what)
        {
            bool up = !sm.IsTransitioning && ScreenGuard.StrategyWorld != null && Geo() != default(DateTime);
            if (!up)
            {
                if (Time.realtimeSinceStartup > _next) { Check(what, false); _step = 99; }
                return false;
            }
            Check(what + ", mode=" + MirrorState.Mode, MirrorState.Mode == MirrorMode.Off);
            _next = 0f;
            return true;
        }

        /// <summary>Every way a player can save, load, delete or start a game, then compare the disk.</summary>
        private static void PressEverything(string state)
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null) { Check(state + ": no world to test", false); return; }
            string tree = Tree();
            string name = w.GetSystem<SaveGameSystem>().GetCampaignName();
            DateTime geo = Geo();
            SaveAll(w);
            try { w.HandleEvent(w.GetSystem<SaveGameSystem>().GenerateIronManSaveRequest(default(Artitas.Utils.Optional<Artitas.Systems.WorldState>))); }
            catch (Exception ex) { Log.Exception("safety ironman", ex); }
            w.HandleEvent(new ProcessSaveGameRequestsCommand());
            Key(KeyCode.F9);
            var own = new FileDescriptor(_seed, typeof(SaveGame));
            w.HandleEvent(new LoadGameCommand(own, false));
            SaveGameSystem.LoadGame(own, false);
            AssetReference.ContentManager.Delete(own);
            var sm = XenonautsMain.Instance.ScreenManager;
            Check(state + ": F9, load menu, Continue do nothing", !sm.IsTransitioning && ReferenceEquals(w, ScreenGuard.StrategyWorld));
            Check(state + ": F5, save menu, autosave, ironman, delete change nothing on disk (campaign \"" + name + "\")", Tree() == tree);
            Check(state + ": clock held at " + geo.ToString("s"), state != "ended" || geo == _geo);
            Log.Info("safety: message \"" + (GuestExit.Text ?? "") + "\"");
        }

        // ----------------------------------------------------------------- host

        private static void Host(Runner runner)
        {
            if (Cycling) { CycleHost(runner); return; }
            if (SessionHost.GuestPeerId < 0 || MirrorState.HostJoinFreeze || Replication.DeltaSender.PosSent == 0)
            {
                if (_step == 0) { return; }
            }
            if (_vanishAt == 0f)
            {
                int ms = DebugSettings.GetInt("hostVanishMs", 0);
                _vanishAt = ms > 0 ? Time.realtimeSinceStartup + ms / 1000f : -1f;
            }
            if (_vanishAt > 0f && Time.realtimeSinceStartup >= _vanishAt)
            {
                _vanishAt = -1f;
                Log.Info("safety: host vanishes without a goodbye");
                ((NetManager)AccessTools.Field(typeof(NetTransport), "_manager").GetValue(runner.Transport)).Stop(false);
            }
            switch (_step)
            {
                case 0:
                    if (DebugSettings.GetInt("safetyHostSaves", 0) == 0) { _step = 99; return; }
                    if (_next == 0f) { _next = Time.realtimeSinceStartup + 4f; }
                    if (Wait(4f)) { return; }
                    Log.Info("safety: host saves at " + Geo().ToString("s") + " " + Scratch());
                    SaveAll(ScreenGuard.StrategyWorld);
                    _step = 1;
                    return;
                case 1:
                    if (Wait(4f)) { return; }
                    Check("host wrote F5, named and auto saves [" + Tree() + "]", Files().Count >= 3);
                    Check("nothing left in the co-op folder " + Scratch(), Scratch() == "scratch=[]");
                    foreach (string f in Files())
                    {
                        var d = new FileDescriptor(f, typeof(SaveGame));
                        AssetReference.ContentManager.Load(d, false);
                        SaveGame s = AssetReference.ContentManager.Get(d).Get<SaveGame>();
                        Log.Info("safety: " + Path.GetFileName(f) + " needs ["
                            + string.Join(", ", s.activeContentPacks.Select(x => x.DisplayName).ToArray()) + "]");
                        Check("game can load it", SaveGameSystem.CanLoadSaveGame(d));
                        Check("does not list this mod", s.activeContentPacks.All(x => !x.DisplayName.Contains("Co-op")));
                    }
                    Check("guest still joined", SessionHost.GuestPeerId >= 0);
                    // Another program (a virus scanner, a cloud sync) holds the saves open during the next F5.
                    _before = Tree();
                    _locks = Files().Select(x => new FileStream(x, FileMode.Open, FileAccess.Read, FileShare.Read)).ToList();
                    Key(KeyCode.F5);
                    _next = 0f;
                    Wait(5f);
                    _step = 2;
                    return;
                case 2:
                    if (Wait(5f)) { return; }
                    Check("saves in use elsewhere stay whole [" + Tree() + "]", _before.Split(';').All(x => Tree().Contains(x.Trim())));
                    foreach (FileStream l in _locks) { l.Dispose(); }
                    Key(KeyCode.F5);
                    Wait(5f);
                    _step = 3;
                    return;
                case 3:
                    if (Wait(5f)) { return; }
                    Check("F5 works again once they are free [" + Tree() + "]", Tree() != _before);
                    Check("every file is still a save the game can load",
                        Files().All(x => x.EndsWith(".json") && SaveGameSystem.CanLoadSaveGame(new FileDescriptor(x, typeof(SaveGame)))));
                    Check("guest still joined", SessionHost.GuestPeerId >= 0);
                    _step = 99;
                    return;
            }
        }

        // --------------------------------------------------------------- shared

        /// <summary>F5, the save menu with a typed name, and the daily autosave.</summary>
        private static void SaveAll(World w)
        {
            Key(KeyCode.F5);
            w.HandleEvent(Named("named"));
            w.GetSystem<SaveGameSystem>().RequestAutoSave(StrategyConstants.SaveGameGroups.AUTO_USER, false, false);
        }

        /// <summary>A save of the map under a name, as the save menu asks for it. The game itself never deletes these.</summary>
        internal static SaveGameRequest Named(string name)
        {
            var group = XenonautsConstants.SaveGameGroups.USER
                .Suffix(new SaveGameGroup.StringInformationSegment(SaveGameGroup.InformationSegment.InformationType.Identity
                    | SaveGameGroup.InformationSegment.InformationType.Display, name))
                .Suffix(new SaveGameGroup.GameScreensInformationSegment(
                    SaveGameGroup.InformationSegment.InformationType.None, GameScreens.Strategy));
            return new SaveGameRequest(name, group, DateTime.Now);
        }

        internal static void Key(KeyCode key)
        {
            World w = ScreenGuard.StrategyWorld;
            w.GetSystem<StrategySaveGameSystem>().HandleSaveGameKeyboardShortcut(
                new Common.Input.KeyboardCodeStateReport(Vector2.zero, Common.Input.DataStructures.KeyState.Down,
                    key, Common.Input.DataStructures.Modifiers.None));
        }

        private static float _homeAt;

        /// <summary>A fresh profile opens on the welcome page; go to the page with the Continue button.</summary>
        internal static bool Home(Common.Screens.ScreenManager<GameScreens> sm)
        {
            if (UnityEngine.Object.FindObjectOfType<Xenonauts.MainMenu.UI.MainMenuElement>() != null) { return true; }
            if (Time.realtimeSinceStartup < _homeAt) { return false; }
            _homeAt = Time.realtimeSinceStartup + 3f;
            Common.Screens.GlobalGameMain.Instance.SettingsManager.Get<Xenonauts.Common.Settings.GeneralSettings>().SkipWelcome = true;
            object screen = sm.GetScreen(GameScreens.MainMenu);
            AccessTools.Method(screen.GetType(), "MoveUIToHomeState").Invoke(screen, null);
            return false;
        }

        internal static string Continue()
        {
            var el = UnityEngine.Object.FindObjectOfType<Xenonauts.MainMenu.UI.MainMenuElement>();
            if (el == null) { return "<no menu>"; }
            var o = (Artitas.Utils.Optional<FileDescriptor>)AccessTools.Field(el.GetType(), "_continueSaveGame").GetValue(el);
            return o.IsSet ? Short(o.Value.path) : "<nothing>";
        }

        internal static DateTime Geo()
        {
            try { return ScreenGuard.StrategyWorld.FindTagged<GeoscapeClockTag>().GeoscapeDateTime().value; }
            catch { return default(DateTime); }
        }

        private static string PathOf(params string[] parts) { return Path.Combine(Constants.Folders.Save(), Path.Combine(parts)); }

        internal static List<string> Files()
        {
            string root = Constants.Folders.Save();
            return Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f).ToList() : new List<string>();
        }

        private static string Short(string path)
        {
            string root = Path.GetFullPath(Constants.Folders.Save()), full = Path.GetFullPath(path);
            return full.StartsWith(root) ? full.Substring(root.Length).TrimStart('\\', '/') : full;
        }

        /// <summary>Every file below Saves with its size and content hash.</summary>
        internal static string Tree()
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                return string.Join("; ", Files().Select(f => Short(f) + " "
                    + BitConverter.ToString(md5.ComputeHash(File.ReadAllBytes(f)), 0, 4).Replace("-", "")).ToArray());
            }
        }

        /// <summary>Files of ours outside Saves.</summary>
        internal static string Scratch()
        {
            string root = Path.Combine(Constants.Folders.Local(), "x2coop");
            return "scratch=[" + (Directory.Exists(root) ? string.Join("; ", Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName).ToArray()) : "") + "]";
        }
    }
}
#endif
