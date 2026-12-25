// Chungus integration: Nash Doggers. Not part of the upstream mod.
using Artitas;
using HarmonyLib;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Session
{
    /// <summary>
    /// Questions about the world map that are safe while a map is still loading. The world then
    /// already lists its systems, but they are not set up yet, and TimeTransitionSystem.IsPaused()
    /// and StrategyUISystem.StateMachine.State throw.
    /// </summary>
    internal static class MapClock
    {
        private static readonly AccessTools.FieldRef<TimeTransitionSystem, StrategyLogicSystem> Logic =
            AccessTools.FieldRefAccess<TimeTransitionSystem, StrategyLogicSystem>("_strategyLogicSystem");

        /// <summary>The map's clock once it can be asked, otherwise null.</summary>
        internal static TimeTransitionSystem Of(World map)
        {
            TimeTransitionSystem time = map != null ? map.GetSystem<TimeTransitionSystem>() : null;
            return Ready(time) ? time : null;
        }

        internal static bool Ready(TimeTransitionSystem time)
        {
            StrategyLogicSystem logic = time != null ? Logic(time) : null;
            return logic != null && logic.StateMachine != null;
        }

        /// <summary>True when the clock stands. A map that is still loading counts as standing.</summary>
        internal static bool Paused(TimeTransitionSystem time) { return !Ready(time) || time.IsPaused(); }

        /// <summary>True when the map shows this screen (or one inside it). False while it loads.</summary>
        internal static bool Shows(World map, StrategyUIStates screen)
        {
            StrategyUISystem ui = map != null ? map.GetSystem<StrategyUISystem>() : null;
            return ui != null && ui.StateMachine != null && ui.StateMachine.IsInState(screen);
        }
    }
}
