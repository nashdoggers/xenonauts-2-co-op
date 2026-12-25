// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Artitas;
using HarmonyLib;
using Strategy.Systems;
using Xenonauts;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Session
{
    /// <summary>
    /// Host: what a ground battle needs around it.
    ///   - Back from a battle the game first shows the results window. Deaths, loot and money
    ///     only change when the host closes it, in one large step. A guest that got its map before that
    ///     loaded a half finished campaign, broke on the step and had to load again. So the map
    ///     counts as open (<see cref="HostMapReady"/>) only once the results are dealt with.
    ///   - Leaving a battle for the main menu ends the session: a guest would wait for a map that
    ///     may never come. (From the world map it goes on, for a host who only loads another save.)
    ///   - A mission's battle map is rolled when the first player looks at it. The host rolls it as
    ///     soon as the mission is on the map, so the guest's window shows the same one.
    /// </summary>
    internal static class BattleReturn
    {
        private const int StuckMs = 20000; // on the map, no results window, and no word from the game

        private static readonly Stopwatch _noWindow = new Stopwatch();
        private static WeakReference<World> _results; // the map whose results are not dealt with yet
        private static bool _hooked, _fromBattle;

        internal static void Apply(Harmony patcher)
        {
            MethodInfo begin = AccessTools.Method(typeof(MissionSystem), "ProcessCombatResults");
            MethodInfo end = AccessTools.Method(typeof(GroundCombatMission), "TryMoveToNextMissionOrEnd");
            if (begin == null || end == null) { Log.Warn("battle results: methods not found, a guest gets the map before they are closed"); return; }
            // The end first: without it the beginning must not be watched.
            patcher.Patch(end, postfix: new HarmonyMethod(AccessTools.Method(typeof(BattleReturn), nameof(EndPostfix))));
            patcher.Patch(begin, prefix: new HarmonyMethod(AccessTools.Method(typeof(BattleReturn), nameof(BeginPrefix))));
            _hooked = true;
        }

        private static void BeginPrefix(MissionSystem __instance)
        {
            if (!_hooked || __instance.World == null) { return; }
            _results = new WeakReference<World>(__instance.World);
            _noWindow.Reset();
            Log.Info("battle results: open");
        }

        private static void EndPostfix()
        {
            if (_results != null) { Log.Info("battle results: dealt with"); }
            _results = null;
        }

        /// <summary>True while this map still has to take in the battle it came from.</summary>
        internal static bool ResultsOpen(World w)
        {
            World r = null;
            if (_results == null) { return false; }
            if (!_results.TryGetTarget(out r) || !ReferenceEquals(r, w)) { _results = null; return false; }
            var sm = XenonautsMain.Instance.ScreenManager;
            bool window = sm.IsTransitioning || sm.CurrentScreen != GameScreens.Strategy
                || w.GetSystem<StrategyUISystem>().StateMachine.IsInState(StrategyUIStates.GroundMissionResultAll);
            if (window) { _noWindow.Reset(); return true; }
            _noWindow.Start();
            if (_noWindow.ElapsedMilliseconds < StuckMs) { return true; }
            Log.Warn("battle results: no window for " + StuckMs + "ms, going on");
            _results = null;
            return false;
        }

        /// <summary>Host, every frame.</summary>
        internal static void Tick()
        {
            XenonautsMain main = XenonautsMain.Instance;
            var sm = main != null ? main.ScreenManager : null;
            if (sm == null || sm.IsTransitioning) { return; }
            if (sm.CurrentScreen == GameScreens.GroundCombat) { _fromBattle = true; }
            else if (sm.CurrentScreen == GameScreens.Strategy) { _fromBattle = false; }
            else if (sm.CurrentScreen == GameScreens.MainMenu && _fromBattle)
            {
                _fromBattle = false;
                if (!SessionHost.HasGuest) { return; }
                Log.Info("session host: left a battle for the main menu -> ending session");
                Mirror.GuestExit.Notice("Hosting has stopped, because your game went from a battle to the main menu. To play on together, open a campaign, "
                    + "press F6 and click Host a game. Your friend then clicks Join.");
                SessionHost.RequestStop();
            }
        }

        /// <summary>Roll the battle map of a mission a player can click on, as opening its window would.</summary>
        internal static void RollMap(IComponent c)
        {
            var m = c as MissionComponent;
            object mission = m == null ? null : (object)m.value;
            if (!(mission is IMissionWithCreateGCMissionContext)) { return; }
            try
            {
                PropertyInfo kept = AccessTools.Property(mission.GetType(), "CachedGCStateConfiguration");
                object now = kept == null ? null : kept.GetValue(mission, null);
                if (now == null || (bool)AccessTools.Field(now.GetType(), "IsSet").GetValue(now)) { return; }
                Entity icon = m.value.TryGetActivity(StrategyConstants.ACTIVITY_KEY_GEOSCAPE_ICON).GetOrDefault();
                if (icon == null || !icon.HasPosition()) { return; }
                // Not only the roll: the window also looks the map up, and that is written down in the mission.
                ((IMissionWithCreateGCMissionContext)mission).GetGroundMissionInformationData();
                Log.Info("battle map: rolled for " + mission.GetType().Name + " at icon e=" + icon.ID);
            }
            catch (Exception ex)
            {
                if (_rollFailed) { return; }
                _rollFailed = true;
                Log.Exception("battle map roll", ex);
            }
        }

        private static bool _rollFailed;
    }
}
