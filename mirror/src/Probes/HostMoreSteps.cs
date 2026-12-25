#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common;
using Common.DataStructures;
using Common.FSM.Events;
using UnityEngine;
using X2Coop.Net;
using X2Coop.Runtime;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Components.Personnel;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using States = Xenonauts.Strategy.Components.BuildingStateMachineComponent.States;

namespace X2Coop.Probes
{
    /// <summary>
    /// The host actions a new campaign has no room, money or stock for (-x2coop.script=more).
    /// "finish" stands in for the days of building work; everything else is the game's own call.
    /// </summary>
    internal static partial class HostScriptSteps
    {
        internal const string MoreList =
            "cash,base,stock,base,lift,finish,build-out:generator,finish,build-out:living_quarters,build-out:storeroom,build-out:hangar,finish,"
            + "build:living_quarters,fire-scientist,hire-scientist,fire-engineer,hire-engineer,finish,sell,"
            + "make-start,make-order,make-more,make-more,make-less,make-cancel,"
            + "craft-disarm,craft-move,move-items,move-soldier,move-scientist,move-engineer,run:0.2,run:3,craft-arm,"
            + "back-soldier,back-scientist,back-engineer,build-out:workshop,finish,move-engineer,run:2,make-out,"
            + "screens,demolish-hangar,run:1,base-lost,run:1";

        /// <summary>What stands after the colon of a step.</summary>
        internal static string Arg;

        private static void More(Dictionary<string, Func<World, string>> d)
        {
            d["lift"] = Lift;
            d["build-out"] = w => Arg == null ? BuildOut(w) : Bases(w).Count < 2 ? "skip one base only" : Build(w, Bases(w)[1], Arg);
            d["finish"] = Finish;
            d["make-order"] = w => QueueOrder(w, false);
            d["make-out"] = MakeOut;
            d["craft-rename"] = w => { Entity a = Craft(w).LastOrDefault(); if (a == null) { return "skip no aircraft"; } a.AddName("Script One"); return "ok e=" + a.ID; };
            d["back-soldier"] = w => BringBack(w, DivisionTypeComponent.Type.Soldier);
            d["back-scientist"] = w => BringBack(w, DivisionTypeComponent.Type.Scientist);
            d["back-engineer"] = w => BringBack(w, DivisionTypeComponent.Type.Engineer);
            d["demolish-hangar"] = DemolishHangar;
            d["base-lost"] = BaseLost;
            d["screens"] = Screens;
        }

        /// <summary>A new base opens with "Please place the Access Lift": free of its prerequisites, not of its price.</summary>
        private static string Lift(World w)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            Entity site = bases[bases.Count - 1];
            var sys = w.GetSystem<BuildingsManagementSystem>();
            var grid = site.BuildingGridParameters().value;
            Template t = StrategyConstants.ACCESS_LIFT.Get();
            Entity b = t.Create(w);
            b.AddExcludeFromSerialization();
            b.AddBuildingGrid(site.BuildingGrid().value);
            b.AddOrientation(OrientationComponent.Orientation.Horizontal);
            b.AddPosition(Vector3.zero);
            b.AddRotation(Quaternion.identity);
            string why = "no cell";
            // The middle first, so that the rest of the base fits around it.
            for (int i = 0; i < grid.Width * grid.Depth; i++)
            {
                int k = (i + grid.Width * (grid.Depth / 2) + grid.Width / 2) % (grid.Width * grid.Depth);
                var p = new Vector3(k % grid.Width, k / grid.Width, 0f);
                Result r = Orders.BuildLink.MayPlace(sys, site, b, p, Quaternion.identity, true);
                if (r.Failed) { why = Why(r); continue; }
                Second = w2 =>
                {
                    b.RemoveExcludeFromSerialization();
                    sys.ConstructBuilding(site, b, p, Quaternion.identity, false);
                    return "ok e=" + b.ID + " at " + p.x + "," + p.y + " " + b.BuildingStateMachine().State;
                };
                return null;
            }
            w.DeleteEntityImmediately(b.ID);
            return "FAIL " + why;
        }

        private static string Finish(World w)
        {
            var sys = w.GetSystem<BuildingsManagementSystem>();
            var done = new List<string>();
            foreach (Entity site in Bases(w))
            {
                if (!site.HasBuildings()) { continue; }
                foreach (Entity b in site.Buildings().Values.Where(e => e.BuildingStateMachine().State == States.Constructing).OrderBy(e => e.ID).ToList())
                {
                    sys.CompleteBuildingAction(b);
                    done.Add(Name(b) + "=" + b.BuildingStateMachine().State);
                }
            }
            return done.Count > 0 ? "ok " + string.Join(" ", done.ToArray()) : "skip nothing is being built";
        }

        /// <summary>The outpost gets a workshop order of its own.</summary>
        private static string MakeOut(World w)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2 || !bases[1].HasProjectQueues()) { return "skip no second workshop"; }
            Entity q = bases[1].ProjectQueues().Engineering();
            string why = "no project";
            foreach (Entity p in w.GetSystem<ProjectSystem>().Projects.OrderBy(e => e.ID).ToList())
            {
                if (!p.HasProjectType() || p.ProjectType().value != ProjectType.Engineering().value) { continue; }
                Result r = q.ProjectQueue().CanEnqueueProjectSlow(q, p);
                if (r.Failed) { why = Why(r); continue; }
                Entity task = q.ProjectQueue().EnqueueProject(q, p);
                if (task != null) { return "ok e=" + task.ID + " " + Name(p); }
            }
            return "skip " + why;
        }

        private static string BringBack(World w, DivisionTypeComponent.Type t)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            var sys = w.GetSystem<PersonnelManagementSystem>();
            string why = "none there";
            foreach (Entity e in People(w, t).Where(p => BaseOf(p) == bases[1]).ToList())
            {
                Result r = sys.CanTransfer(e, bases[1], bases[0]);
                if (r.Failed) { why = Why(r); continue; }
                sys.Transfer(new[] { e }, bases[0]);
                return "ok e=" + e.ID;
            }
            return "skip " + why;
        }

        /// <summary>The aircraft in it moves to another hangar of the base by itself, if one is free.</summary>
        private static string DemolishHangar(World w)
        {
            var sys = w.GetSystem<BuildingsManagementSystem>();
            foreach (Entity site in Bases(w))
            {
                if (!site.HasBuildings()) { continue; }
                foreach (Entity b in site.Buildings().Values.Where(e => Name(e).StartsWith("hangar", StringComparison.Ordinal)
                    && e.BuildingStateMachine().State == States.Enabled).OrderBy(e => e.ID).ToList())
                {
                    int id = b.ID;
                    if (sys.DemolishBuilding(site, b, false)) { return "ok e=" + id + " of base e=" + site.ID; }
                }
            }
            return "skip no hangar can go";
        }

        /// <summary>The player closes the outpost, as the button on its base screen does.</summary>
        private static string BaseLost(World w)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            Entity b = bases[bases.Count - 1];
            int id = b.ID;
            b.TriggerGeoBaseStateMachine(global::Strategy.Components.MainBase.GeoBaseStateMachineComponent.Triggers.Destroy);
            return "ok e=" + id + " alive bases " + Bases(w).Count;
        }

        private static readonly StrategyUIStates[] Tour =
        {
            StrategyUIStates.MainBase, StrategyUIStates.ResearchQueue, StrategyUIStates.ResearchRecruit, StrategyUIStates.ResearchTransfer,
            StrategyUIStates.EngineeringQueue, StrategyUIStates.EngineeringRecruit, StrategyUIStates.EngineeringTransfer,
            StrategyUIStates.SoldiersManage, StrategyUIStates.SoldiersRecruit, StrategyUIStates.SoldiersMemorial, StrategyUIStates.Armory,
            StrategyUIStates.BaseStoresSell, StrategyUIStates.BaseStoresTransfer, StrategyUIStates.AircraftOverview,
            StrategyUIStates.XenopediaBrowser, StrategyUIStates.GeoscapeMain,
        };
        private static int _tour;
        private static string _seen;

        /// <summary>Only looks: opens every screen of the game, one after the other, and goes back to the map.</summary>
        private static string Screens(World w)
        {
            string at = UiState(w);
            if (_tour > 0 && at != Tour[_tour - 1].ToString()) { _seen += " " + Tour[_tour - 1] + "->" + at; }
            if (_tour == Tour.Length)
            {
                string r = "ok" + (_seen == null ? "" : " elsewhere:" + _seen);
                _tour = 0;
                _seen = null;
                return r;
            }
            StrategyUIStates s = Tour[_tour++];
            // The recruit tabs are opened with the base they are for.
            global::Common.UI.DataStructures.IUIParameters p = s == StrategyUIStates.ResearchRecruit || s == StrategyUIStates.EngineeringRecruit
                ? new GeoBaseContextParameters(Bases(w)[0]) : null;
            w.QueueTrigger(StrategyUITriggers.MoveTo, p, s);
            Second = Screens;
            return null;
        }
    }
}
#endif
