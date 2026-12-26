// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Core.Utils;
using Common.Systems;
using HarmonyLib;
using X2Coop.Mirror;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Session
{
    /// <summary>
    /// The host's own windows were made for one player: a list is read when it opens, a yes/no box remembers what it
    /// was about, and neither is checked again at the click. A guest order in between makes the game throw, and a game
    /// that throws in a button closes itself. So orders wait while the host answers a box, and what the host's click
    /// does to people is checked once more at the moment it is carried out.
    /// </summary>
    internal static class HostHands
    {
        /// <summary>A yes/no box is open, or a click that opens one (or hires) is still waiting to be carried out.</summary>
        internal static bool Deciding(World w)
        {
            if (w == null) { return false; }
            DialogSystem box = w.GetSystem<DialogSystem>();
            if (box != null && box.Active) { return true; }
            foreach (IEvent e in w.QueuedEvents)
            {
                if (e is ShowDialogCommand || e is ShowMultiChoiceDialogCommand || e is ShowInputDialogCommand || e is HirePersonnelCommand) { return true; }
            }
            return false;
        }

        internal static void Apply(Harmony patcher)
        {
            Type t = typeof(PersonnelManagementSystem);
            Guard(patcher, AccessTools.DeclaredMethod(t, "Hire", new[] { typeof(HirePersonnelCommand) }), nameof(HirePrefix));
            Guard(patcher, AccessTools.DeclaredMethod(t, "Fire", new[] { typeof(FirePersonnelCommand) }), nameof(FirePrefix));
            // The other Transfer calls this one.
            Guard(patcher, AccessTools.DeclaredMethod(t, "Transfer", new[] { typeof(IEnumerable<TTuple<Entity, float>>), typeof(Entity) }), nameof(TransferPrefix));
        }

        private static void Guard(Harmony patcher, System.Reflection.MethodBase target, string prefix)
        {
            if (target == null) { Log.Warn("host hands: nothing to guard for " + prefix); return; }
            patcher.Patch(target, prefix: new HarmonyMethod(typeof(HostHands), prefix));
        }

        // All or nothing: the screens clear their ticks after the click, so a part that went through would go unnoticed.

        private static bool HirePrefix(PersonnelManagementSystem __instance, HirePersonnelCommand __0)
        {
            try
            {
                // Without a pool or without names the game picks the people itself.
                if (MirrorState.Mode != MirrorMode.Off || __0.HiringPool == null || __0.Personnel == null) { return true; }
                Entity pool = __0.HiringPool;
                if (Each(__0.Personnel, e => e.HasAssignedPersonnelOwner() && Equals(e.AssignedPersonnelOwner().Value, pool))) { return true; }
                Refuse(__instance, "hire", "The guest has just hired one of them. Nobody was hired. Please pick again.");
                return false;
            }
            catch (Exception ex) { Log.Exception("hire check", ex); return true; }
        }

        private static bool FirePrefix(PersonnelManagementSystem __instance, FirePersonnelCommand __0)
        {
            try
            {
                if (MirrorState.Mode != MirrorMode.Off || __0.Personnel == null || Each(__0.Personnel, e => Can(e, ActorAssignment.Fired))) { return true; }
                Refuse(__instance, "fire", "Something has changed here. Nobody was dismissed. Please pick again.");
                return false;
            }
            catch (Exception ex) { Log.Exception("fire check", ex); return true; }
        }

        private static bool TransferPrefix(PersonnelManagementSystem __instance, IEnumerable<TTuple<Entity, float>> __0)
        {
            try
            {
                if (MirrorState.Mode != MirrorMode.Off || __0 == null || Each(__0.Select(t => t.X), e => Can(e, ActorAssignment.Travelling))) { return true; }
                Refuse(__instance, "transfer", "Something has changed here. Nobody was transferred. Please pick again.");
                return false;
            }
            catch (Exception ex) { Log.Exception("transfer check", ex); return true; }
        }

        /// <summary>The game's own question before this step. It throws when the answer is no.</summary>
        private static bool Can(Entity e, ActorAssignment next) { return e.CanTriggerUserActorAssignmentStateMachine(next); }

        /// <summary>Also false when somebody is named twice: a list that shifted under the host's ticks does that.</summary>
        private static bool Each(IEnumerable<Entity> people, Func<Entity, bool> fits)
        {
            var seen = new HashSet<Entity>();
            return people.All(e => e != null && e.IsAlive() && seen.Add(e) && fits(e));
        }

        private static void Refuse(PersonnelManagementSystem system, string what, string text)
        {
            Log.Warn("host hands: " + what + " dropped, the people in it changed since the click");
            system.World.QueueEvent(new Common.UI.Toasts.ShowToastCommand(text, Common.Constants.DEFAULT_TOAST_LIFETIME));
        }
    }
}
