// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using UnityEngine;
using X2Coop.Battle;
using X2Coop.Orders;
using X2Coop.Research;

namespace X2Coop.UI
{
    /// <summary>
    /// What the host lets the guest do. Everything is allowed from the start (-x2coop.allowAll=0 starts with
    /// the old, careful choices). Each switch stays in its own section; this is the one button for all of them.
    /// </summary>
    internal static class Permissions
    {
        /// <summary>What a switch begins as when its own start option is not given.</summary>
        internal static int Start { get { return DebugSettings.GetInt("allowAll", 1) != 0 ? 1 : 0; } }

        private static bool All
        {
            get
            {
                return ResearchLink.HostAllows && EngineeringLink.Allowed && BuildLink.HostAllowed && AircraftLink.HostAllows
                    && BattleSwitches.Watch && BattleSwitches.Command && TimeLink.GuestMayAll
                    && AirWatch.AirCombatLink.HostAllows;
            }
        }

        internal static void AllowAll()
        {
            ResearchLink.HostAllows = true;
            if (!EngineeringLink.Allowed) { EngineeringLink.Allowed = true; }
            if (!BuildLink.HostAllowed) { BuildLink.HostAllowed = true; }
            AircraftLink.Allow(true);
            BattleSwitches.SetWatch(true);
            BattleSwitches.SetCommand(true);
            TimeLink.AllowAll();
            AirWatch.AirCombatLink.Allow(true);
            Log.Info("ui: the host allows the guest everything");
        }

        /// <summary>The host's part of the F6 window, above the sections.</summary>
        internal static void Draw(GUIStyle hint)
        {
            if (All) { GUILayout.Label("Your friend may do everything. To keep something to yourself, open its part below.", hint); }
            else if (GUILayout.Button("Allow everything")) { AllowAll(); }
        }
    }
}
