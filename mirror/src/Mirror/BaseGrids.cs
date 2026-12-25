// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Linq;
using Artitas;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Mirror
{
    /// <summary>
    /// A base keeps its floor plan in BuildingGridComponent, which is never saved or sent: each game
    /// fills it when a finished building is linked to a base. On the guest a new building arrives one
    /// component at a time, so that moment never comes and the building is missing from the plan.
    /// This hands it the plan of its base, the same assignment the game makes after loading a save.
    /// </summary>
    internal static class BaseGrids
    {
        private static float _next;
        private static bool _faulted;

        internal static void GuestTick(float now)
        {
            if (now < _next || MirrorState.Mode != MirrorMode.Active) { return; }
            _next = now + 0.5f;
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null || w.IsMutationDelayed()) { return; }
            try
            {
                int added = 0;
                foreach (Entity site in w.GetSystem<GeoBaseSystem>().GetAliveGeoBases())
                {
                    if (!site.HasBuildingGrid() || !site.HasBuildings()) { continue; }
                    foreach (Entity b in site.Buildings().Values.ToArray())
                    {
                        if (b.HasBuildingGrid() || !StrategyArchetypes.GridBuilding.Accepts(b)) { continue; }
                        b.AddBuildingGrid(site.BuildingGrid().value);
                        added++;
                    }
                }
                if (added > 0) { Log.Info("base grid: placed " + added + " building(s)"); }
            }
            catch (Exception ex)
            {
                _next = now + 10f;
                if (!_faulted) { _faulted = true; Log.Exception("base grid", ex); }
            }
        }
    }
}
