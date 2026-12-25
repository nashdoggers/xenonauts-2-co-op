// Chungus integration: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using Artitas;
using Common.Mechanics.Factions;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Orders;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Probes
{
    /// <summary>
    /// Plays a list of steps, on either side: -x2coop.reviewPlan=ready,wait4000,pause,...
    ///   ready   the map is live for both and the clock runs     wait&lt;ms&gt;  time passes
    ///   again   host: a guest got a fresh copy after this step began
    ///   pause / resume   the F6 panel's pause button (host), or a request (guest)
    ///   press   host: a speed button on the map                 menu   guest: main menu, as from the pause menu
    ///   reload  guest: the Reload map button                    stop   guest: the Leave button
    ///   gone    host: the guest is no longer there
    ///   grid    guest: from now on the building panel is open on the dearest building
    ///   poor / rich   host: money 1000, or 20 million more
    ///   own     guest: a new campaign of its own, once the main menu is there
    ///   join    guest: the Join button with the host's address   dial   guest: straight to the network, past the button
    ///   say     what the F6 panel says
    /// Logs clock, pause and map once a second, so a run can be read without the mod's own lines.
    /// </summary>
    internal static class ReviewProbe
    {
        private static string[] _plan;
        private static int _at;
        private static float _since = -1f, _nextLine;
        private static bool _sawFreeze, _grid;
        private static BuildCellsMsg _lastCells;

        internal static void Tick(Runtime.Runner runner)
        {
            if (_plan == null)
            {
                string p = DebugSettings.Get("reviewPlan");
                _plan = string.IsNullOrEmpty(p) ? new string[0] : p.Split(',');
            }
            if (_plan.Length == 0 || runner.Transport == null) { return; }
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now >= _nextLine) { _nextLine = now + 1f; Line(runner); }
                if (_grid) { Grid(runner); }
                if (_at >= _plan.Length) { return; }
                if (_since < 0f) { _since = now; _sawFreeze = false; }
                if (MirrorState.HostJoinFreeze) { _sawFreeze = true; }
                if (!Run(runner, _plan[_at], now - _since)) { return; }
                Log.Info("review: step " + (_at + 1) + "/" + _plan.Length + " " + _plan[_at] + " done");
                _at++;
                _since = -1f;
            }
            catch (Exception ex) { Log.Exception("review step " + (_at + 1), ex); _at = int.MaxValue; }
        }

        private static bool Hosting(Runtime.Runner r) { return r.Transport.CurrentRole == NetTransport.Role.Host; }

        // The game throws here while the campaign is still loading.
        private static string Paused(TimeTransitionSystem t)
        {
            try { return t != null ? t.IsPaused().ToString() : "-"; }
            catch (NullReferenceException) { return "loading"; }
        }

        private static void Line(Runtime.Runner r)
        {
            World w = ScreenGuard.StrategyWorld;
            TimeTransitionSystem t = w != null ? w.GetSystem<TimeTransitionSystem>() : null;
            Entity clock = w != null ? w.FindTagged<Xenonauts.Strategy.Components.MainBase.GeoscapeClockTag>() : null;
            Log.Info("review: clock=" + (clock != null ? clock.GeoscapeDateTime().value.ToString("MM-dd HH:mm:ss") : "none")
                + " paused=" + Paused(t) + " holds=" + Traverse.Create(typeof(TimeLink)).Field("_holds").GetValue()
                + " mode=" + MirrorState.Mode + " guest=" + SessionHost.HasGuest + " role=" + r.Transport.CurrentRole
                + " rx=" + Replication.DeltaSink.Deltas);
        }

        private static void Grid(Runtime.Runner r)
        {
            BuildLink.ProbeGrid(r);
            BuildCellsMsg c = BuildLink.GuestCells;
            if (c == null || ReferenceEquals(c, _lastCells)) { return; }
            _lastCells = c;
            int fits = 0;
            foreach (byte b in c.Cells) { if (b != 0) { fits++; } }
            Log.Info("review: grid funds=" + BuildLink.GuestView.Funds + " revision=" + BuildLink.GuestView.Revision
                + " fits=" + fits + " reason=\"" + c.Reason.Replace("\n", " / ") + "\"");
        }

        private static bool Run(Runtime.Runner r, string step, float passed)
        {
            if (step.StartsWith("wait", StringComparison.Ordinal)) { return passed >= int.Parse(step.Substring(4)) / 1000f; }
            World w = ScreenGuard.StrategyWorld;
            TimeTransitionSystem t = w != null ? w.GetSystem<TimeTransitionSystem>() : null;
            switch (step)
            {
                case "ready":
                    return Hosting(r) ? SessionHost.HasGuest && !MirrorState.HostJoinFreeze && Paused(t) == "False"
                        : MirrorState.Active && Traverse.Create(typeof(TimeLink)).Field("_view").GetValue() != null;
                case "again": return _sawFreeze && !MirrorState.HostJoinFreeze && SessionHost.HasGuest;
                case "gone": return !SessionHost.HasGuest;
                case "pause":
                case "resume":
                    if (Hosting(r)) { AccessTools.Method(typeof(TimeLink), "HostPause").Invoke(null, new object[] { step == "pause" }); }
                    else { AccessTools.Method(typeof(TimeLink), "Ask").Invoke(null, new object[] { step == "pause" ? TimeAction.Pause : TimeAction.Resume, 0 }); }
                    return true;
                case "press": AccessTools.Method(typeof(TimeLink), "Press").Invoke(null, new object[] { 2, true }); return true;
                case "menu":
                    var sm = XenonautsMain.Instance.ScreenManager;
                    if (sm.IsTransitioning) { return false; }
                    Log.Info("review: menu accepted=" + sm.RequestMoveTo(GameScreens.MainMenu, null, true));
                    return true;
                case "reload":
                    Log.Info("review: reload sent=" + SessionClient.RequestResync(ResyncReason.ManualRequest, "review reload"));
                    return true;
                case "stop": r.Transport.Stop(); return true;
                case "grid":
                    _grid = true;
                    Log.Info("review: mouse on a window=" + Traverse.Create(typeof(AircraftGuest)).Property("OnWindow").GetValue());
                    return true;
                case "own":
                    var menu = XenonautsMain.Instance.ScreenManager;
                    if (menu.IsTransitioning || menu.CurrentScreen != GameScreens.MainMenu || MirrorState.Mode != MirrorMode.Off) { return false; }
                    var solo = Xenonauts.Strategy.NewGameParameters.Prototypes.NewGame("Solo", XenonautsConstants.DifficultyConfigs.DEFAULT,
                        false, false, false, false, false);
                    Log.Info("review: own campaign accepted=" + menu.RequestMoveTo(GameScreens.Strategy, solo, true));
                    return true;
                case "join":
                    if (w == null || XenonautsMain.Instance.ScreenManager.IsTransitioning) { return false; }
                    Traverse.Create(typeof(UI.CoopPanel)).Field("_ipText").SetValue("127.0.0.1");
                    AccessTools.Method(typeof(UI.CoopPanel), "OnJoinClicked").Invoke(null, null);
                    return true;
                case "dial": r.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort)); return true;
                case "say":
                    var view = (UI.PanelView)Traverse.Create(typeof(UI.CoopPanel)).Field("_view").GetValue();
                    var state = (UI.CoopPanelState)Traverse.Create(typeof(UI.CoopPanel)).Field("State").GetValue();
                    Log.Info("review: panel \"" + view.Title + "\" / \"" + view.Help + "\" / note \"" + state.Note + "\"");
                    return true;
                case "poor":
                case "rich":
                    Entity us = w.GetPlayer(Xenonauts.XenonautsConstants.Players.XENONAUT);
                    us.DeltaCash(step == "rich" ? 20000000f : 1000f - us.Cash().Value);
                    return true;
                default: throw new ArgumentException("unknown step " + step);
            }
        }
    }
}
#endif
