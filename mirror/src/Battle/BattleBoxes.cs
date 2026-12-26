// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Code.Screens.Common.Systems;
using Common;
using Common.UI.Toasts;
using HarmonyLib;
using Xenonauts;
using Xenonauts.Common.Events;
using Xenonauts.Common.UI.Elements;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Systems.Objectives;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// The host's menus and yes/no boxes in a battle were made for one player: nothing moves behind them. A guest's
    /// order does. The game then drops the host's save without a word, and takes a Yes to "leave now?" also when a
    /// soldier has walked out since it asked. Both are checked once more at the host's click. New orders wait while a
    /// box is open (BattleOrders.Take), so what was true at the first click is still true at the Yes.
    /// </summary>
    internal static class BattleBoxes
    {
        private static MethodInfo _canSave;

        internal static void Apply(Harmony patcher)
        {
            _canSave = AccessTools.Method(typeof(SaveGameSystem), "CanQueueSaveGameRequest");
            if (_canSave == null) { Log.Warn("battle boxes: the game's save check is missing"); }
            // The clicks before the box, not the Yes: on an overwrite the Yes deletes the old file first.
            Patch(patcher, typeof(AbstractPauseMenuElement<GroundCombatUIState>), "SaveAndQuit", nameof(SavePrefix));
            Patch(patcher, typeof(AbstractSaveMenuElement<GroundCombatUIState>), "SaveSaveGameFirstPass", nameof(SavePrefix));
            // The Yes of the two boxes that ask whether to leave. The Abort mission button does not come through here.
            Patch(patcher, typeof(AbortMissionGCObjective), "<EndIfAllInsideExtraction>b__9_0", nameof(LeavePrefix));
            Patch(patcher, typeof(CaptureResourcesPlayerGCObjective), "<EndIfAllInsideExtraction>b__43_0", nameof(LeavePrefix));
        }

        private static void Patch(Harmony patcher, Type type, string method, string prefix)
        {
            try
            {
                MethodInfo target = AccessTools.DeclaredMethod(type, method);
                if (target == null) { Log.Warn("battle boxes: not guarded, method missing: " + type.Name + "." + method); return; }
                patcher.Patch(target, prefix: new HarmonyMethod(typeof(BattleBoxes), prefix));
            }
            catch (Exception ex) { Log.Exception("battle boxes " + type.Name + "." + method, ex); }
        }

        /// <summary>False keeps the menu open, and the host reads why.</summary>
        private static bool SavePrefix(object __instance)
        {
            try
            {
                World w = Traverse.Create(__instance).Property("World").GetValue<World>();
                if (!BattleOrders.Shared(w)) { return true; }
                bool moving = BattleOrders.Running || w.GetSystem<ActionSystem>().IsBusy;
                if (!moving && WouldSave(w)) { return true; }
                Log.Info("battle: the host cannot save now, " + (moving ? "a soldier is moving" : "the game says no"));
                w.QueueEvent(new ShowToastCommand(BattleWords.NotSaved(moving), Constants.DEFAULT_TOAST_LIFETIME));
                return false;
            }
            catch (Exception ex) { Log.Exception("battle save check", ex); return true; }
        }

        /// <summary>The game's own question. After a no it throws the save away and closes the menu as if all was well.</summary>
        private static bool WouldSave(World w)
        {
            var saves = w.GetSystem<SaveGameSystem>();
            return _canSave == null || saves == null
                || (bool)_canSave.Invoke(saves, new object[] { new SaveGameRequest(XenonautsConstants.SaveGameGroups.USER, default(Optional<Artitas.Systems.WorldState>)) });
        }

        /// <summary>The box was only shown because the same check said yes. False: somebody has walked out since.</summary>
        private static bool LeavePrefix(AbortMissionGCObjective __instance)
        {
            try
            {
                Entity owner = __instance.Owner;
                int down;
                if (!BattleOrders.Shared(owner.World) || AbortMissionGCObjective.CheckIfAutoExtractIsSafe(owner, out down)) { return true; }
                Log.Info("battle: the host's yes to leaving is out of date, a soldier is outside the zone");
                owner.World.QueueEvent(new ShowToastCommand(BattleWords.LeftZone, Constants.DEFAULT_TOAST_LIFETIME));
                return false;
            }
            catch (Exception ex) { Log.Exception("battle leave check", ex); return true; }
        }
    }
}
