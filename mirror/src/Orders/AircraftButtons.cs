// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.DataStructures;
using Common.FSM.Events;
using Common.Systems;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using X2Coop.Mirror;
using X2Coop.Net;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using MissionWindow = global::Strategy.UI.Elements.GroundMissionInfoElement;

namespace X2Coop.Orders
{
    /// <summary>
    /// The guest flies with the game's own buttons: Intercept on a UFO, the start button of a mission that
    /// begins with a flight, the map's launch button, and a squadron's patrol, return and new target. Each
    /// becomes the order AircraftGuest already sends from F6; the game's own handler never runs here.
    ///
    /// The game's launch window may open on the guest: it only reads the world, and hands what was chosen to
    /// the functions it was opened with. Here those are ours, so its launch button sends the order.
    /// </summary>
    internal static class AircraftButtons
    {
        private const string Gone = "The host does not have that on the map any more";

        private static readonly MethodInfo Fast = AccessTools.Method(typeof(AirLaunchControlElement), "OnFastLaunch");
        private static readonly MethodInfo Checks = AccessTools.Method(typeof(MissionWindow), "OnActCheckPlayerPrerequisites");
        private static readonly PropertyInfo MissionParams = AccessTools.Property(typeof(MissionWindow), "Params");

        private static World _world;
        private static Entity _target; // what the open launch window is about
        private static Entity[] _planes; // the aircraft it lists, once it is open
        private static readonly FieldInfo Hangared = AccessTools.Field(typeof(AirLaunchControlElement), "_hangaredAircraft");

        internal static void Apply(Harmony patcher)
        {
            On(patcher, typeof(AirUFOInfoElement), "OnIntercept", nameof(InterceptPrefix));
            On(patcher, typeof(AirSquadronInfoElement), "OnPatrolLocalArea", nameof(PatrolPrefix));
            On(patcher, typeof(AirSquadronInfoElement), "OnReturnToBase", nameof(ReturnPrefix));
            On(patcher, typeof(AirSquadronInfoElement), "OnSelectNewTarget", nameof(NewTargetPrefix));
            On(patcher, typeof(MissionWindow), "OnAct", nameof(MissionPrefix));
            On(patcher, typeof(MissionWindow), "OnActFinalPass", nameof(MissionGoPrefix));
            On(patcher, typeof(AirLaunchControlElement), "OnSlowLaunch", nameof(LaunchPrefix));
            On(patcher, typeof(GeoscapePickingSystem), "OnClick", nameof(IconPrefix));
            // Every other road to this window is refused before it gets there.
            GuestScreens.Allow(StrategyUIStates.AirLaunchControl);
        }

        private static void On(Harmony patcher, Type window, string method, string prefix)
        {
            try
            {
                patcher.Patch(AccessTools.DeclaredMethod(window, method), prefix: new HarmonyMethod(typeof(AircraftButtons), prefix));
                Log.Info("aircraft: patch-applied " + window.Name + "." + method);
            }
            catch (Exception ex) { Log.Exception("aircraft button " + window.Name + "." + method, ex); }
        }

        /// <summary>A player clicked on the guest's copy of the campaign.</summary>
        private static bool Ours { get { return MirrorState.Mode != MirrorMode.Off && !Replication.StateApplier.InScope; } }

        /// <summary>Does one click and shows why not if it cannot. False: the game's own handler is skipped.</summary>
        private static bool Answer(Func<string> click)
        {
            try
            {
                string why = AircraftGuest.Blocked ?? click();
                if (why != null) { GuestScreens.Refusals++; GuestScreens.Tell(why); Log.Info("aircraft: button not carried out (" + why + ")"); }
            }
            catch (Exception ex)
            {
                Log.Exception("aircraft button", ex);
                GuestScreens.Tell("That did not work. Try it in F6, under Aircraft.");
            }
            return false;
        }

        // ------------------------------------------------------------------ a squadron's window

        private static bool PatrolPrefix(AirSquadronInfoElement __instance, Entity __0) { return !Ours || Command(__instance, __0, AircraftAction.Patrol); }

        private static bool ReturnPrefix(AirSquadronInfoElement __instance, Entity __0) { return !Ours || Command(__instance, __0, AircraftAction.Return); }

        private static bool Command(AirSquadronInfoElement window, Entity squadron, AircraftAction action)
        {
            return Answer(() =>
            {
                int key = AircraftGuest.KeyOf(squadron);
                if (key == 0) { return Gone; }
                window.DiscardAndDismiss();
                return AircraftGuest.Ask(action, new[] { key }, 0, Vector2.zero);
            });
        }

        private static bool NewTargetPrefix(AirSquadronInfoElement __instance, Entity __0)
        {
            return !Ours || Answer(() =>
            {
                if (AircraftGuest.KeyOf(__0) == 0) { return Gone; }
                __instance.DiscardAndDismiss();
                MapPick.Start((target, place) => Answer(() =>
                {
                    int key = AircraftGuest.KeyOf(__0);
                    return key == 0 ? Gone : AircraftGuest.Ask(AircraftAction.Redirect, new[] { key }, AircraftGuest.TargetKey(target), place);
                }));
                return null;
            });
        }

        // ------------------------------------------------------------------ roads to the launch window

        private static bool InterceptPrefix(AirUFOInfoElement __instance, Entity __0)
        {
            return !Ours || Answer(() =>
            {
                if (AircraftGuest.TargetKey(__0) == 0) { return Gone; }
                __instance.DiscardAndDismiss();
                Open(__0, XenonautSquadronSystem.AirCombatStartSelector);
                return null;
            });
        }

        /// <summary>The map's launch button. True when this request for a target was that button.</summary>
        internal static bool PickTarget(object parameters)
        {
            var asked = parameters as GeoscapeSelectTargetElement.Parameters;
            if (asked == null || asked.OnTargetSelected == null || !(asked.OnTargetSelected.Target is GeoscapeMainElement)) { return false; }
            Answer(() =>
            {
                MapPick.Start((target, place) =>
                {
                    if (target != null) { Open(target, XenonautSquadronSystem.DefaultStartSelector); }
                    else { AircraftGuest.ChooseFor(place); }
                });
                return null;
            });
            return true;
        }

        // The game's checks and its "are you sure" come first, as on the host; they end in OnActFinalPass.
        private static bool MissionPrefix(MissionWindow __instance)
        {
            return !Ours || !BeginsWithFlight(__instance) || Answer(() => { Checks.Invoke(__instance, null); return null; });
        }

        private static bool MissionGoPrefix(MissionWindow __instance)
        {
            return !Ours || !BeginsWithFlight(__instance) || Answer(() =>
            {
                Entity site = AircraftGuest.SiteOf(ParamsOf(__instance).Activity);
                if (site == null) { return Gone; }
                __instance.DiscardAndDismiss();
                Open(site, XenonautSquadronSystem.GroundCombatStartSelector);
                return null;
            });
        }

        private static MissionWindow.Parameters ParamsOf(MissionWindow window) { return (MissionWindow.Parameters)MissionParams.GetValue(window, null); }

        /// <summary>
        /// The game would open the launch window (AlienGroundMission.OnStart). Other missions start at once or ask for a crew,
        /// which stays with the host. Judged by the mission: a window PopupLink opened brings no start function of the game's.
        /// </summary>
        private static bool BeginsWithFlight(MissionWindow window)
        {
            try
            {
                MissionWindow.Parameters p = ParamsOf(window);
                if (p == null || p.OnStart == null || p.Activity == null || !p.Activity.HasActivityController()) { return false; }
                Entity mission = p.Activity.ActivityController().Value;
                if (mission == null || !mission.HasMission() || !mission.Mission().DefinitionIs<AlienGroundMissionDefinition>()) { return false; }
                var own = mission.Mission().As<IMissionWithCustomStrikeTeam>();
                return own == null || !own.CustomStrikeTeam.IsSet;
            }
            catch (Exception ex) { Log.Exception("aircraft mission button", ex); return false; }
        }

        // ------------------------------------------------------------------ the launch window

        private static void Open(Entity target, Func<IList<Entity>, Entity, Entity, bool, bool> ticked)
        {
            _target = target;
            _planes = null;
            _world = target.World;
            _world.QueueTrigger(StrategyUITriggers.ShowModal,
                new AirLaunchControlElement.Parameters(target, ticked, () => true, () => { }, NoCrew, CanLaunch, Launch),
                StrategyUIStates.AirLaunchControl, StrategyUISystem.ShowModalParameters.Default(0));
        }

        private static void NoCrew(Entity home, Entity dropship, Entity target) { GuestScreens.Tell("Only the host can choose who flies"); }

        /// <summary>The game shows a refusal of this as its own message and leaves the window open.</summary>
        private static Result CanLaunch(IList<Entity> planes, Entity target)
        {
            try
            {
                string why = AircraftGuest.Blocked;
                return why != null ? Result.Fail(why) : AlienGroundMission.OnCanLaunch(planes, target);
            }
            catch (Exception ex) { Log.Exception("aircraft launch check", ex); return Result.Success; } // the host checks again
        }

        private static void Launch(IList<Entity> planes, Entity target)
        {
            Answer(() =>
            {
                int to = AircraftGuest.TargetKey(target);
                int[] units = planes.Select(p => AircraftGuest.KeyOf(p)).ToArray();
                return to == 0 || units.Contains(0) ? Gone : AircraftGuest.Ask(AircraftAction.Launch, units, to, Vector2.zero);
            });
        }

        // A plain click with one dropship ticked goes to its crew screen, which is the host's. The game's
        // right click launches, and asks first when seats are empty or a soldier would be left behind.
        private static bool LaunchPrefix(AirLaunchControlElement __instance, PointerEventData __0)
        {
            if (!Ours) { return true; }
            try { Fast.Invoke(__instance, new object[] { __0 }); }
            catch (Exception ex) { Log.Exception("aircraft launch", ex); }
            return false;
        }

        private static bool IconPrefix() { return !MapPick.TakesClick; }

        /// <summary>
        /// Guest, every frame. Alone, time stands still while the launch window is open; here the host plays
        /// on, and a window about a target or an aircraft that is gone throws at the next touch.
        /// </summary>
        internal static void Tick()
        {
            if (_target == null) { return; }
            World w = Session.SaveReceiver.MirrorWorld;
            bool same = w != null && ReferenceEquals(w, _world);
            bool open = same && GuestScreens.Current(w.GetSystem<StrategyUISystem>()) == StrategyUIStates.AirLaunchControl;
            if (open && _planes == null) { _planes = Listed(); }
            bool there = same && _target.IsAlive(); // the game empties a world it closes; asking one of its entities then throws
            if (same && there && (!open || _planes.All(p => p.IsAlive()))) { return; }
            // Its questions (empty seats, a soldier left behind) hand their answer to the window: it must still be there then.
            if (same && w.GetSystem<DialogSystem>().Active) { return; }
            _target = null;
            _planes = null;
            if (!open) { return; }
            w.QueueTrigger(StrategyUITriggers.Hide);
            GuestScreens.Tell(there ? "The aircraft have changed. Open that window again." : Gone);
        }

        private static Entity[] Listed()
        {
            AirLaunchControlElement window = Resources.FindObjectsOfTypeAll<AirLaunchControlElement>().FirstOrDefault(x => x.gameObject.scene.IsValid());
            var all = window == null || Hangared == null ? null : Hangared.GetValue(window) as IEnumerable<Entity>;
            return all == null ? new Entity[0] : all.ToArray();
        }
    }
}
