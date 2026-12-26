using System;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Common.RPG;
using HarmonyLib;
using Strategy.Systems;
using Xenonauts.Common.Components.Combatant;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Replication
{
    /// <summary>
    /// The game changes some components on the live object and never re-adds them, so the capture
    /// in <see cref="ReplicationSource"/> does not see it and the guest keeps the old value: shop
    /// prices after a purchase or the market update, soldier training progress, UFO landing counts,
    /// the mission director's region counters, a building's neighbour bonuses, name and portrait
    /// counters, used callsigns, hints shown, bonuses taken away again, the list of fights and who was in them.
    /// Each of those methods gets a postfix here that notes
    /// the changed component; the next flush sends it as a normal update.
    /// x2coop.inPlaceMarks=0 turns this off.
    /// </summary>
    internal static class InPlaceMarks
    {
        private static readonly List<IComponent> Changed = new List<IComponent>();
        private static readonly Dictionary<long, KeyValuePair<int, int>> Owned = new Dictionary<long, KeyValuePair<int, int>>(); // entity and component id, when the owner is known
        private static readonly AccessTools.FieldRef<ModifierSystem, Family> Managers = AccessTools.FieldRefAccess<ModifierSystem, Family>("_manager");
        private static readonly AccessTools.FieldRef<KeyedCounterSystem, Entity> Counters = AccessTools.FieldRefAccess<KeyedCounterSystem, Entity>("_keyedCounterStorage");
        private static bool _faulted;

        /// <summary>Cleared only by the scripted test, to show the difference in one run.</summary>
        internal static bool Enabled = true;

        internal static void Apply(Harmony patcher)
        {
            if (DebugSettings.GetInt("inPlaceMarks", 1) == 0) { return; }
            Patch(patcher, typeof(TradingSystem), "Buy", nameof(ShopPostfix));
            Patch(patcher, typeof(TradingSystem), "Sell", nameof(ShopPostfix));
            Patch(patcher, typeof(TradingSystem), "ApplyBuyMarketUpdate", nameof(MarketPostfix));
            Patch(patcher, typeof(TradingSystem), "ApplySellMarketUpdate", nameof(MarketPostfix));
            Patch(patcher, typeof(ProgressComponent), "DeltaProgressPoints", nameof(SelfPostfix));
            Patch(patcher, typeof(ProgressComponent), "Accumulate", nameof(SelfPostfix));
            Patch(patcher, typeof(ProgressHistoryComponent), "RegisterUpgrade", nameof(SelfPostfix));
            Patch(patcher, typeof(HistoryComponent), "Delta", nameof(SelfPostfix));
            Patch(patcher, typeof(HistoryComponent), "Set", nameof(SelfPostfix));
            Patch(patcher, typeof(MissionSpawnCategoryBookkeepingComponent), "IncrementCounter", nameof(SelfPostfix));
            Patch(patcher, typeof(BuildingsManagementSystem), "RecalculateAdjacencyEffects", nameof(NeighbourPostfix));
            Patch(patcher, typeof(PortraitBookkeepingComponent), "IncrementCounter", nameof(SelfPostfix));
            Patch(patcher, typeof(KeyedCounterSystem), "GetNextCounter", nameof(CounterPostfix));
            Patch(patcher, typeof(Xenonauts.Common.NationalityProfile.StrategyNationalityProfileSystem), "PickRandomCallSign", nameof(CallsignPostfix));
            // Which hints were shown, and the switch that turns them off.
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(Xenonauts.Common.Tutorials.TutorialNotificationSystem)))
            {
                if (m.Name != "ShowTutorialNotification" && m.Name != "DisableTutorialNotifications") { continue; }
                Patch(patcher, m.DeclaringType, m.Name, nameof(HintPostfix), Array.ConvertAll(m.GetParameters(), x => x.ParameterType));
            }
            // Every air fight and battle is written into the campaign's list, and into that of each aircraft and soldier in it.
            foreach (Type mission in new[] { typeof(Xenonauts.Strategy.Data.Missions.AirCombatMission), typeof(Xenonauts.Strategy.Data.Missions.GroundCombatMission) })
            {
                foreach (string step in new[] { "RegisterGlobalMissionHistory", "RecordMissionOutcome", "RegisterCombatantMissionHistory" })
                {
                    Patch(patcher, mission, step, nameof(FightPostfix));
                }
            }
            // Taking a bonus away again only edits the list it was in: a switched off laboratory kept it on the guest.
            Patch(patcher, typeof(ModifierSystem), "Handle", nameof(ModifierPostfix), typeof(ModifierEvent));
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(ModifierSystem)))
            {
                ParameterInfo[] p = m.GetParameters();
                if (!m.Name.Contains("egisterModifier") && !m.Name.Contains("egisterAllModifiers") || p.Length == 0 || p[0].ParameterType != typeof(Guid)) { continue; }
                Patch(patcher, typeof(ModifierSystem), m.Name, nameof(ManagerPostfix), Array.ConvertAll(p, x => x.ParameterType));
            }
        }

        private static void Patch(Harmony patcher, Type type, string name, string postfix, params Type[] args)
        {
            try
            {
                MethodInfo m = args.Length == 0 ? AccessTools.Method(type, name) : AccessTools.Method(type, name, args);
                if (m == null) { Log.Warn("capture: in-place method not found: " + type.Name + "." + name); return; }
                patcher.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(InPlaceMarks), postfix)));
            }
            catch (Exception ex) { Log.Exception("capture in-place patch " + type.Name + "." + name, ex); }
        }

        private static void ShopPostfix(Entity shop) { Market(shop); }

        private static void MarketPostfix(Entity market) { Market(market); }

        private static void Market(Entity shop)
        {
            try
            {
                if (shop == null) { return; }
                if (shop.HasMarketBuyPrice()) { Note(shop.MarketBuyPrice()); }
                if (shop.HasMarketSellPrice()) { Note(shop.MarketSellPrice()); }
            }
            catch (Exception ex) { Fault(ex); }
        }

        private static void NeighbourPostfix(Entity building)
        {
            try { if (building.HasAdjacencyEffectsBookkeeping()) { Note(building.AdjacencyEffectsBookkeeping()); } }
            catch (Exception ex) { Fault(ex); }
        }

        private static void SelfPostfix(IComponent __instance) { Note(__instance); }

        private static void CounterPostfix(KeyedCounterSystem __instance)
        {
            try { if (Watching) { Note(Counters(__instance), typeof(global::Strategy.Components.KeyedCounterComponent)); } }
            catch (Exception ex) { Fault(ex); }
        }

        /// <summary>A new aircraft's pilot takes a callsign, which is only added to the player's list of used ones.</summary>
        private static void CallsignPostfix(Entity __0)
        {
            try { if (Watching) { Note(__0, typeof(UsedCallsignsComponent)); } }
            catch (Exception ex) { Fault(ex); }
        }

        private static void FightPostfix(Entity __0)
        {
            try
            {
                if (!Watching || __0 == null || __0.World != Session.ScreenGuard.StrategyWorld) { return; }
                if (__0.HasMissionCombatants())
                {
                    foreach (Entity e in __0.MissionCombatants().Values) { Note(e, typeof(CombatantMissionHistoryComponent)); }
                }
                var campaign = __0.World.GetSystem<Xenonauts.Common.Systems.CampaignLogicSystem>();
                if (campaign != null) { Note(campaign.Campaign, typeof(MissionHistoryComponent)); }
            }
            catch (Exception ex) { Fault(ex); }
        }

        private static void HintPostfix(Xenonauts.Common.Tutorials.TutorialNotificationSystem __instance)
        {
            try
            {
                World w = Session.ScreenGuard.StrategyWorld;
                if (!Watching || __instance.World != w) { return; }
                Note(__instance.GetTutorialStateStorage(), typeof(Xenonauts.Common.Tutorials.TutorialsComponent));
                Note(w.GetSystem<Xenonauts.Common.Systems.CampaignLogicSystem>().Campaign, typeof(Xenonauts.Common.Campaign.CampaignSettingsComponent));
            }
            catch (Exception ex) { Fault(ex); }
        }

        private static void ManagerPostfix(ModifierSystem __instance)
        {
            try
            {
                if (!Watching || __instance.World != Session.ScreenGuard.StrategyWorld) { return; }
                foreach (Entity e in Managers(__instance)) { Note(e, typeof(ModifierManagerComponent)); break; }
            }
            catch (Exception ex) { Fault(ex); }
        }

        private static void ModifierPostfix(ModifierSystem __instance, ModifierEvent __0)
        {
            try
            {
                if (!Watching || __instance.World != Session.ScreenGuard.StrategyWorld || __0.Modifier == null || !__0.Target.IsX) { return; }
                Entity e = __0.Target.X as Entity;
                if (e == null) { return; }
                // One that is passed on to somebody else is remembered here, and arrives there as an event of its own.
                if (__0.Modifier is RetargetedModifier) { Note(e, typeof(RetargetedModifierStorageComponent)); return; }
                IModifierStorageComponent kept = e.GetModifierStorage(__0.Modifier.GetType());
                if (kept != null) { Note(e, kept.GetType()); }
            }
            catch (Exception ex) { Fault(ex); }
        }

        // Battles use some of these types too, and nothing is captured there.
        private static bool Watching { get { return Enabled && Session.SessionHost.HasGuest && Session.ScreenGuard.StrategyWorld != null; } }

        private static void Note(Entity e, Type type)
        {
            int id;
            if (e == null || !e.World.ComponentManager.Lookup.TypeToId.TryGetValue(type, out id)) { return; }
            Owned[((long)e.ID << 32) | (uint)id] = new KeyValuePair<int, int>(e.ID, id);
        }

        private static void Note(IComponent c)
        {
            if (c == null || !Watching) { return; }
            // By reference: these types compare by content.
            for (int i = 0; i < Changed.Count; i++) { if (ReferenceEquals(Changed[i], c)) { return; } }
            Changed.Add(c);
        }

        /// <summary>
        /// Find the owner of each noted component and hand it to the capture. A copy that was never
        /// attached has no owner and is dropped; if it is added later, the normal capture sees it.
        /// </summary>
        internal static void Drain(World w, Action<int, int, IComponent> mark)
        {
            if (Changed.Count == 0 && Owned.Count == 0) { return; }
            try
            {
                foreach (KeyValuePair<int, int> o in Owned.Values)
                {
                    IComponent live = w.EntityManager.IsAlive(o.Key) ? w.ComponentManager.GetComponent(o.Key, o.Value) : null;
                    if (live != null) { mark(o.Key, o.Value, live); }
                }
                foreach (IComponent c in Changed)
                {
                    int id;
                    if (!w.ComponentManager.Lookup.TypeToId.TryGetValue(c.GetType(), out id)) { continue; }
                    var bag = w.ComponentManager.Components[id];
                    for (int eid = 0; bag != null && eid < bag.Count; eid++)
                    {
                        if (ReferenceEquals(bag[eid], c)) { mark(eid, id, c); break; }
                    }
                }
            }
            catch (Exception ex) { Fault(ex); }
            Changed.Clear();
            Owned.Clear();
        }

        internal static void Reset() { Changed.Clear(); Owned.Clear(); _faulted = false; }

        private static void Fault(Exception ex)
        {
            if (!_faulted) { _faulted = true; Log.Exception("capture in-place", ex); }
        }
    }
}
