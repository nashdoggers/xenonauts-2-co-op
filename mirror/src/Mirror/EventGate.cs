using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using Common.Ink;
using Common.RPG;
using HarmonyLib;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.EntityEffects;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Mirror
{
    /// <summary>
    /// Campaign events the guest must see but not run.
    ///
    /// A streamed project at full progress makes the guest's own ProjectSystem
    /// finish it: it writes the finish date in place, runs the project's rewards
    /// and starts follow-up projects as guest-only entities. The firewall sees
    /// none of that, because it is in-place writes and template creates. The host
    /// streams every result, so on the live mirror the finish is skipped, and its
    /// story popups and dialogue are shown once the finished state arrives.
    ///
    /// A squadron gets its click action when it takes off, also by an in-place write.
    /// The streamed squadron already has it, so the guest had it twice.
    ///
    /// When a chased UFO is gone, the game sends the squadron on patrol: a new
    /// waypoint and new orders, which on the guest were extra entities.
    /// Neighbour bonuses of buildings were worked out again on the guest from a
    /// half-streamed building, which threw every frame until it asked for a resync.
    ///
    /// Bonuses and penalties (armour of an aircraft, wounds, buildings) are worked out by the host:
    /// a new aircraft that arrived with its armour fitted got the bonus a second time on the guest,
    /// in the list the game keeps of them, which is edited in place.
    /// </summary>
    internal static class EventGate
    {
        /// <summary>Projects whose story was already shown this session.</summary>
        private static readonly HashSet<int> _shown = new HashSet<int>();

        internal static void Apply(Harmony patcher)
        {
            // Both CheckProjectFinished overloads: progress arrived, state arrived.
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(ProjectSystem)))
            {
                if (m.Name == "CheckProjectFinished") { On(patcher, m, nameof(CheckPrefix), null); }
                else if (m.Name == "ResolveProjects") { On(patcher, m, nameof(ResolvePrefix), null); }
                // A project started and finished in one host tick arrives already finished.
                else if (m.Name == "SetupSharedProjectTaskFSMConfiguration") { On(patcher, m, null, nameof(NewTaskPostfix)); }
            }
            // Cancels what left a research or workshop queue. The task is often gone already
            // on the guest, which threw; the host streams the task's state.
            HostOnly(patcher, typeof(ProjectSystem), "HandleProjectQueueUpdate");
            // Pays for, or pays back, a changed workshop order and claims its items.
            HostOnly(patcher, typeof(ProjectSystem), "HandleQuantityUpdate");
            HostOnly(patcher, typeof(XenonautSquadronSystem), "OnXenonautSquadronEnterAirborne");
            HostOnly(patcher, typeof(GeoscapeAirTheaterOfWarSystem), "OnTargetEscaped");
            HostOnly(patcher, typeof(GeoscapeAirTheaterOfWarSystem), "OnTargetCrashed");
            HostOnly(patcher, typeof(GeoscapeAirTheaterOfWarSystem), "OnTargetLanded");
            HostOnly(patcher, typeof(XenonautAircraftSystem), "OnTargetUndetected"); // the same patrol order, when the radar loses the target
            // Both: a mark that is never worked off would stay in the world.
            HostOnly(patcher, typeof(BuildingsManagementSystem), "MarkNeighboursAndSelfToRecalculateAdjacencyEffects");
            HostOnly(patcher, typeof(BuildingsManagementSystem), "UpdateAdjacencyEffects");
            On(patcher, AccessTools.Method(typeof(ModifierSystem), "Handle", new[] { typeof(ModifierEvent) }), nameof(ModifierPrefix), null);
        }

        internal static void Reset()
        {
            _shown.Clear();
        }

        private static void On(Harmony patcher, MethodInfo target, string prefix, string postfix)
        {
            try
            {
                patcher.Patch(target,
                    prefix == null ? null : new HarmonyMethod(typeof(EventGate), prefix),
                    postfix == null ? null : new HarmonyMethod(typeof(EventGate), postfix));
                Log.Info("event-gate: patch-applied " + target.DeclaringType.Name + "." + target.Name);
            }
            catch (Exception ex) { Log.Exception("event-gate patch " + (target != null ? target.Name : "?"), ex); }
        }

        private static void HostOnly(Harmony patcher, Type system, string method)
        {
            On(patcher, AccessTools.Method(system, method), nameof(HostOnlyPrefix), null);
        }

        // Also while the guest loads: the host's save holds the result already.
        private static bool HostOnlyPrefix() { return MirrorState.Mode == MirrorMode.Off; }

        // Only on the live campaign map. A battle or an air fight has its own world and its own rules.
        private static bool ModifierPrefix(ModifierSystem __instance) { return !Live(__instance); }

        private static bool Live(BaseSystem system)
        {
            return MirrorState.Active && system != null && DebugSettings.GetInt("eventGate", 1) != 0
                && ReferenceEquals(system.World, Session.SaveReceiver.MirrorWorld);
        }

        private static bool ResolvePrefix(ProjectSystem __instance)
        {
            return !Live(__instance);
        }

        private static bool CheckPrefix(ProjectSystem __instance, Entity __0)
        {
            if (!Live(__instance)) { return true; }
            ShowStory(__0);
            return false;
        }

        private static void NewTaskPostfix(ProjectSystem __instance, Entity __0)
        {
            if (Live(__instance)) { ShowStory(__0); }
        }

        private static void ShowStory(Entity task)
        {
            try
            {
                if (!task.HasProjectStateMachine() || !task.HasProject()) { return; }
                var fsm = task.ProjectStateMachine();
                if (!fsm.IsInState(ProjectStateMachineComponent.States.Finished)) { return; }
                if (!_shown.Add(((Entity)task.Project()).ID)) { return; }
                int n = Show(fsm.RawEntryEffects, ProjectStateMachineComponent.States.Finished, task)
                    + Show(fsm.RawTriggerEffects, ProjectStateMachineComponent.Triggers.Finish, task);
                Log.Info("event-gate: project finished by the host, task=" + task.ID + " story=" + n);
            }
            catch (Exception ex) { Log.Exception("event-gate story", ex); }
        }

        private static int Show(IDictionary byKey, object key, Entity task)
        {
            return byKey != null && byKey.Contains(key) ? Show(byKey[key] as IEnumerable, task) : 0;
        }

        private static int Show(IEnumerable effects, Entity task)
        {
            int n = 0;
            if (effects == null) { return n; }
            foreach (object e in effects)
            {
                if (IsStory(e))
                {
                    var talk = (e as EventEffect)?.Event as BeginInkStoryCommand;
                    if (talk != null) { Play((IEntityEffect)e, talk, task); }
                    else { EntityEffectExtensions.ApplyEffect((IEntityEffect)e, task); }
                    n++;
                }
                else { n += Show(e as IEnumerable, task); }
            }
            return n;
        }

        /// <summary>
        /// Story dialogues play once per campaign, and the count is streamed. The host has
        /// played this one already, so hide its count while the guest starts its own copy.
        /// </summary>
        private static void Play(IEntityEffect effect, BeginInkStoryCommand talk, Entity task)
        {
            InkStoryPlaybackTrackerComponent played = null;
            foreach (Entity e in task.World.FindAllEntitiesMatching(Matcher.All<InkStoryPlaybackTrackerComponent>()))
            {
                played = e.InkStoryPlaybackTracker();
            }
            int count = played != null && played.ContainsKey(talk.StoryReference) ? played[talk.StoryReference] : 0;
            Log.Info("event-gate: dialogue, already played by the host=" + count);
            if (count == 0) { EntityEffectExtensions.ApplyEffect(effect, task); return; }
            played[talk.StoryReference] = 0;
            try { EntityEffectExtensions.ApplyEffect(effect, task); }
            finally { played[talk.StoryReference] = count; }
        }

        /// <summary>Popups that only show text. Not ShowDialogEffect: its buttons run effects.</summary>
        private static bool IsStory(object e)
        {
            return e is ShowDetailedGeoscapeModalEffect || e is ShowGenericGeoscapeModalEffect
                || e is ShowStrategyIntroEffect || e is ShowUFODelegationEffect
                || (e is EventEffect && ((EventEffect)e).Event is BeginInkStoryCommand);
        }
    }
}
