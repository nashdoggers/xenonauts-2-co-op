// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.DataStructures;
using GroundCombat.Systems;
using HarmonyLib;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Boards.Natures;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// What a soldier carries and what lies at their feet. Reading works on both PCs; <see cref="Move"/> runs
    /// on the host only and does in one go what the game's own pack screen does between opening and closing.
    /// </summary>
    internal static class BattlePack
    {
        private static readonly IInventorySlotType Primary = Slot("CombatantSlots:Primary"), Secondary = Slot("CombatantSlots:Secondary"),
            Belt = Slot("CombatantSlots:Belt"), Backpack = Slot("CombatantSlots:Backpack"), OnGround = Slot("ContainerSlots:Ground");

        private static IInventorySlotType Slot(string name)
        {
            var m = AccessTools.Method("Xenonauts.Common.Components.Item." + name);
            if (m == null) { Log.Warn("battle-pack: no slot " + name); return null; }
            return m.Invoke(null, null) as IInventorySlotType;
        }

        private static IInventorySlotType Type(string place)
        {
            switch (place)
            {
                case BattlePlaces.Hand: return Primary;
                case BattlePlaces.Other: return Secondary;
                case BattlePlaces.Belt: return Belt;
                case BattlePlaces.Pack: return Backpack;
                case BattlePlaces.Ground: return OnGround;
                default: return null;
            }
        }

        // ---- reading ----

        /// <summary>The heap at the soldier's feet, or null. Never makes one, unlike the game's OpenGroundContainer.</summary>
        internal static Entity Heap(World w, Entity soldier)
        {
            if (!soldier.HasAddress()) { return null; }
            var tile = w.GetSystem<GCBoardSystem>().Board.GetSlot(soldier.Address().value);
            return tile == null ? null : tile.FirstOrDefault(x => x.IsAlive() && x.HasLayer() && x.Layer().Has((Layer)2048) && x.HasInventorySlots());
        }

        private static IEnumerable<Entity> SlotsOf(Entity owner)
        {
            return owner == null || !owner.HasInventorySlots() ? Enumerable.Empty<Entity>()
                : owner.InventorySlots().Where(s => s != null && s.IsAlive() && s.HasInventorySlotType());
        }

        internal static List<Entity> In(Entity owner, string place)
        {
            IInventorySlotType type = Type(place);
            // Whatever lies in the heap counts as on the ground, in whichever of its slots.
            return SlotsOf(owner).Where(s => place == BattlePlaces.Ground || (type != null && s.InventorySlotType().Is(type)))
                .Where(s => s.HasInventory()).SelectMany(s => s.Inventory()).Where(i => i != null && i.IsAlive()).Distinct().ToList();
        }

        /// <summary>Where this soldier has the item, or null when it is neither on them nor at their feet.</summary>
        internal static string PlaceOf(Entity soldier, Entity heap, Entity item)
        {
            foreach (string p in BattlePlaces.OnSoldier) { if (In(soldier, p).Contains(item)) { return p; } }
            return In(heap, BattlePlaces.Ground).Contains(item) ? BattlePlaces.Ground : null;
        }

        internal static Entity Magazine(Entity weapon)
        {
            return weapon.IsReloadable() && weapon.HasLoadedAmmo() ? weapon.LoadedAmmo().Value : null;
        }

        /// <summary>
        /// Can this go into the weapon from where the soldier has it? Only from the belt or a hand, as with the game's
        /// own reload buttons: what is in the backpack has to be taken out first, and that costs time.
        /// </summary>
        internal static bool CanLoad(Entity soldier, Entity weapon, Entity magazine)
        {
            string at = PlaceOf(soldier, null, magazine);
            return (at == BattlePlaces.Belt || BattlePlaces.IsHand(at)) && magazine.IsMemberOfAmmo() && magazine.HasShots() && magazine.Shots().Value > 0f
                && weapon.IsReloadable() && !weapon.FreeReload() && weapon.IsAmmoCompatible(magazine);
        }

        /// <summary>The weapon in hand this magazine would do something for, or null.</summary>
        internal static Entity WeaponFor(Entity soldier, Entity magazine)
        {
            foreach (Entity gun in In(soldier, BattlePlaces.Hand).Concat(In(soldier, BattlePlaces.Other)))
            {
                if (!CanLoad(soldier, gun, magazine)) { continue; }
                Entity inside = Magazine(gun);
                if (inside == null || !Equals(inside.Name(), magazine.Name()) || inside.Shots().Value < magazine.Shots().Value) { return gun; }
            }
            return null;
        }

        /// <summary>
        /// Time units for the move, or -1 when it cannot be told. By the game's own sums, from the slots as they are now.
        /// </summary>
        internal static float Cost(Entity soldier, Entity heap, Entity item, string place)
        {
            if (place == BattlePlaces.Unload) { return 0f; } // free in the game too
            Entity from = item.HasCarrier() ? item.Carrier().Value : null;
            IInventorySlotType type = Type(place);
            Entity to = SlotsOf(place == BattlePlaces.Ground ? heap : soldier).FirstOrDefault(s => type != null && s.InventorySlotType().Is(type));
            return from == null || to == null ? -1f : new InventoryMovementTrackingComponent().CalculateCostOfMove(soldier, item, from, to);
        }

        // ---- moving, host only ----

        /// <summary>As the pack screen's own: without the switch the game moves things for nothing.</summary>
        private static InventoryParameters Paid()
        {
            InventoryParameters p = GCInventoryParameters.Default.Copy();
            p.Set("processItemRequests", true);
            p.Set("ignoreItemRequests", true);
            p.Set("applyItemTransferenceCost", true);
            return p;
        }

        internal static BattleCode Move(World w, Entity soldier, Entity item, string place, ref string detail)
        {
            // The game keeps one open pack for the whole battle: the host's own screen comes first.
            if (w.GetSystem<GroundCombatUIStateSystem>().StateMachine.IsInState(GroundCombatUIState.Inventory)) { return BattleCode.HostInPack; }
            if (!soldier.GCCombatantMeta().CanShowInventory()) { return BattleCode.NotAble; }
            Entity heap = Heap(w, soldier);
            BattleCode no = Check(soldier, heap, item, place);
            if (no != BattleCode.None) { return no; }
            if (heap == null && (place == BattlePlaces.Unload || place == BattlePlaces.Ground))
            {
                heap = GCInventorySystem.OpenGroundContainer(w, soldier.Address().value);
            }
            try { return Shift(w, w.GetSystem<GCInventorySystem>(), soldier, heap, item, place, ref detail); }
            finally { if (heap != null && heap.IsAlive()) { GCInventorySystem.CloseGroundContainer(heap); } } // an empty heap goes
        }

        /// <summary>None: the order makes sense for where the item is now.</summary>
        internal static BattleCode Check(Entity soldier, Entity heap, Entity item, string place)
        {
            string from = item == null ? null : PlaceOf(soldier, heap, item);
            if (from == null) { return BattleCode.ItemGone; }
            if (from == place) { return BattleCode.AlreadySo; }
            if (place == BattlePlaces.Unload) { return from == BattlePlaces.Ground || Magazine(item) == null ? BattleCode.NoSuchMode : BattleCode.None; }
            return Type(place) == null ? BattleCode.GameRefused : BattleCode.None;
        }

        /// <summary>The move with its price. Needs no screen and no board, so tests/pack runs it in a world without the game.</summary>
        internal static BattleCode Shift(World w, GCInventorySystem packs, Entity soldier, Entity heap, Entity item, string place, ref string detail)
        {
            string from = PlaceOf(soldier, heap, item);
            bool unload = place == BattlePlaces.Unload;
            Entity moved = unload ? Magazine(item) : item;
            Entity was = moved.HasCarrier() ? moved.Carrier().Value : null;
            // Asked first: the game would say "not enough time" on the host's screen, about an order the host never gave.
            if (Cost(soldier, heap, item, place) > soldier.AvailableTU()) { return BattleCode.NotEnoughTime; }
            Entity oldSoldier = packs.ActiveSoldier, oldHeap = packs.GroundContainer;
            try
            {
                packs.ActiveSoldier = soldier;
                packs.GroundContainer = heap;
                soldier.AddInventoryMovementTracking(new InventoryMovementTrackingComponent());
                if (unload) { packs.TryRemoveAmmoFromFirearm(item); }
                else
                {
                    Result fits = packs.TryFitInInventory(place == BattlePlaces.Ground ? heap : soldier, item, new[] { Type(place) },
                        Enumerable.Empty<IInventorySlotType>(), Paid());
                    if (!fits.Succeeded) { detail = fits.FormattedMessages ?? string.Empty; return BattleCode.NoRoom; }
                }
                Entity now = moved.HasCarrier() ? moved.Carrier().Value : null;
                if (Equals(was, now)) { return BattleCode.NoRoom; }

                // From here on as InventoryPanelElement.OnExit.
                float cost = soldier.InventoryMovementTracking().GetTotalCostOfMoves();
                if (cost > 0f) { soldier.DeltaTimeUnits(-cost); }
                w.HandleEvent(new RecalculateTUPenaltyCommand(soldier));
                if (BattlePlaces.IsHand(from) || BattlePlaces.IsHand(place))
                {
                    Entity hold = In(soldier, BattlePlaces.Hand).Concat(In(soldier, BattlePlaces.Other)).FirstOrDefault();
                    w.QueueEvent(new SwitchToItemAndPanelCommand(soldier, hold, true));
                }
                Log.Info("battle-pack: soldier " + soldier.ID + " item " + item.ID + " " + from + " -> " + place + " for " + cost);
                return BattleCode.Done;
            }
            finally
            {
                if (soldier.HasInventoryMovementTracking()) { soldier.RemoveInventoryMovementTracking(); }
                packs.ActiveSoldier = oldSoldier;
                packs.GroundContainer = oldHeap;
            }
        }
    }
}
