// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Linq;
using Artitas;
using Common.Boards;
using HarmonyLib;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Mirror
{
    /// <summary>
    /// An inventory slot with a grid (a backpack, a plane's cargo) keeps it in BoardComponent, which is
    /// never saved or sent. The game makes it when the slot's last part arrives together with its size;
    /// on the guest the parts of a new slot arrive one at a time, so often no grid was made and the
    /// Armory threw for that soldier. This lets the game's own method make the missing ones.
    /// </summary>
    internal static class SlotBoards
    {
        private static readonly AccessTools.FieldRef<InventorySystem, Family> Slots = AccessTools.FieldRefAccess<InventorySystem, Family>("_inventorySlotsWithBoard");
        private static readonly Action<InventorySystem, Entity, BoardParamsComponent> Generate =
            AccessTools.MethodDelegate<Action<InventorySystem, Entity, BoardParamsComponent>>(AccessTools.Method(typeof(InventorySystem), "GenerateBoard"));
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
                InventorySystem inventory = w.GetSystem<StrategyInventorySystem>();
                Family slots = inventory != null ? Slots(inventory) : null;
                if (slots == null) { return; }
                int made = 0;
                foreach (Entity slot in slots.Entities.ToArray())
                {
                    if (!slot.HasBoard())
                    {
                        if (!slot.HasBoardParams()) { continue; }
                        Generate(inventory, slot, slot.BoardParams()); // hands it to the items inside as well
                        made++;
                    }
                    if (!slot.HasInventory()) { continue; }
                    foreach (Entity item in slot.Inventory().Values)
                    {
                        if (!item.HasBoard()) { item.AddBoard(slot.Board().value); }
                    }
                }
                if (made > 0) { Log.Info("slot grid: made " + made); }
            }
            catch (Exception ex)
            {
                _next = now + 10f;
                if (!_faulted) { _faulted = true; Log.Exception("slot grid", ex); }
            }
        }
    }
}
