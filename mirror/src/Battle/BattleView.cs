using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Artitas;
using Common.Boards;
using Common.Cameras;
using Common.Components;
using HarmonyLib;
using X2Coop.Mirror;
using X2Coop.Session;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.UI.Components;
using Xenonauts.GroundCombat.UI.Fragments;
using Xenonauts.GroundCombat.UI.Systems;

namespace X2Coop.Battle
{
    /// <summary>
    /// What belongs to the guest's own screen while it commands soldiers: who is selected, the fire
    /// mode picked, the floor shown, the camera. The game keeps these in the battle world and in its
    /// saves, so the firewall would drop the guest's and the host's would overwrite them. While the
    /// guest commands, its own changes to them stand and the host's are ignored. Nothing in this list
    /// changes what a battle does.
    /// </summary>
    internal static class BattleView
    {
        private static readonly HashSet<Type> Types = new HashSet<Type>
        {
            typeof(SelectedCombatant), typeof(Selector), typeof(SelectedAbilityComponent),
            typeof(CurrentFloorComponent), typeof(UpperVisibleFloorComponent), typeof(HighlightComponent),
        };

        private static bool _on;
        private static int _camera = -1;

        /// <summary>Set every frame. World: the guest's copy of the battle.</summary>
        internal static void Set(bool on, World w)
        {
            _on = on;
            Entity camera = on && w != null ? w.FindTagged<ActiveCameraTag>() : null;
            _camera = camera == null ? -1 : camera.ID;
        }

        /// <summary>The firewall lets this change of the guest's own through.</summary>
        internal static bool Own(Type type, int entity)
        {
            return _on && (entity == _camera || Types.Contains(type) || type == typeof(TurnStatusComponent));
        }

        /// <summary>A change from the host that must not disturb the guest's screen.</summary>
        internal static bool Ignore(Type type, int entity) { return _on && (entity == _camera || Types.Contains(type)); }

        /// <summary>The host's End Turn click marks every soldier that has moved as done, the guest's too. Who is done is each player's own mark.</summary>
        internal static bool HostsDone(IComponent c)
        {
            var s = c as TurnStatusComponent;
            return _on && s != null && s.IsFinished();
        }

        /// <summary>Not compared between the two PCs in a battle: each has its own.</summary>
        internal static bool Differs(World w, Type type)
        {
            return (Types.Contains(type) || type == typeof(TurnStatusComponent)) && BattleWatch.IsBattle(w);
        }

        // ---- the invisible thing the game aims at when no unit is under the mouse ----

        private static readonly FieldInfo AimAt = AccessTools.Field(typeof(SelectionFrameFragment), "_temporaryTarget");

        internal static void Apply(Harmony patcher)
        {
            patcher.Patch(AccessTools.Method(typeof(SelectionFrameFragment), "Enable"),
                prefix: new HarmonyMethod(typeof(BattleView), nameof(AimPrefix)),
                finalizer: new HarmonyMethod(typeof(BattleView), nameof(AimFinalizer)));
            var label = new HarmonyMethod(typeof(BattleView), nameof(MarkersOnly));
            patcher.Patch(AccessTools.Method(typeof(GCWorldSpaceUISystem), "CreateShotPathVisualizationAsArc"), transpiler: label);
            patcher.Patch(AccessTools.Method(typeof(global::GroundCombat.UI.Fragments.AbilityTimeUnitOutlinePreviewFragment), "CreateRegionVisualization"), transpiler: label);
            patcher.Patch(AccessTools.Method(typeof(global::Xenonauts.GroundCombat.Utils.GroundCombatObjectLabelExtensions), "RetrieveObjectLabelEntity"), transpiler: label);
            patcher.Patch(AccessTools.Method(typeof(global::Common.ObjectLabels.Components.LinkedObjectLabelEntityExtensions), "UpdateLinkedTextObjectLabel"), transpiler: label);
        }

        // ---- the arc of a throw, the outline of a reach, and the numbers at the mouse and on a path ----

        /// <summary>
        /// The game marks what it draws while the player aims as not saved, except these four. The firewall then took
        /// the guest's arc for a change to the battle: the game crashed drawing it, and after three the whole battle
        /// was loaded again. The numbers ("+30 HP", "100%", time units) could not be taken away again and piled up. The
        /// host's went to the guest like a part of the battle.
        /// </summary>
        private static IEnumerable<CodeInstruction> MarkersOnly(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
        {
            MethodInfo make = AccessTools.Method(typeof(World), nameof(World.CreateEntity)), marker = AccessTools.Method(typeof(BattleView), nameof(Marker));
            var all = new List<CodeInstruction>(code);
            int found = 0;
            foreach (CodeInstruction c in all)
            {
                if (c.Calls(marker)) { found++; } // attached before
                if (!c.Calls(make)) { continue; }
                c.opcode = OpCodes.Call;
                c.operand = marker;
                found++;
            }
            if (found != 1) { throw new InvalidOperationException(__originalMethod.Name + " makes " + found + " markers, not one"); }
            return all;
        }

        private static Entity Marker(World w)
        {
            Entity e = w.CreateEntity();
            e.AddExcludeFromSerialization();
            return e;
        }

        /// <summary>
        /// The game makes it in the world itself. On the guest it is marked as not saved, which is what the
        /// firewall goes by to tell the screen's own things from the battle's. __state: 0 not a guest, 1 the
        /// target is there already, 2 it is about to be made.
        /// </summary>
        private static void AimPrefix(SelectionFrameFragment __instance, out int __state)
        {
            __state = MirrorState.Mode == MirrorMode.Off ? 0 : AimAt != null && AimAt.GetValue(__instance) == null ? 2 : 1;
            if (__state != 0) { GuestScreens.Scratch++; }
        }

        private static void AimFinalizer(SelectionFrameFragment __instance, int __state)
        {
            if (__state == 0) { return; }
            try
            {
                var aim = AimAt == null ? null : AimAt.GetValue(__instance) as Entity;
                if (aim != null && aim.IsAlive() && !aim.HasExcludeFromSerialization()) { aim.AddExcludeFromSerialization(); }
                // Its number was free in the save, and the host uses the same number for something else: without this
                // the host's changes to that landed on the target. No World.CreateEntity here, so nobody else tells the map.
                if (__state == 2 && aim != null && aim.IsAlive() && MirrorState.Active && ReferenceEquals(aim.World, SaveReceiver.MirrorWorld))
                {
                    Replication.StateApplier.Map?.MadeHere(aim.ID);
                }
            }
            catch (Exception ex) { Log.Exception("battle-view aim", ex); }
            finally { GuestScreens.Scratch--; }
        }
    }
}
