#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Core.Utils;
using Artitas.Utils;
using Common;
using Common.DataStructures;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using HarmonyLib;
using UnityEngine;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Components.Personnel;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Prerequisites;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Slot = System.ValueTuple<Artitas.Entity, Xenonauts.Common.Components.Item.IInventorySlotType>;

namespace X2Coop.Probes
{
    /// <summary>
    /// The player actions of <see cref="HostScript"/>. Each makes the same call as the button in the
    /// game's own screens and returns "ok ...", "skip ..." (not possible in this campaign) or "FAIL ...".
    /// </summary>
    internal static partial class HostScriptSteps
    {
        // The order matters: people are let go before others are hired (beds are full at the start), and
        // what the outpost needs is ordered before the month passes and used after it.
        internal const string Default =
            "cash,speed,base,rename-base,build,build-cancel,build,build-off,build-on,build-demolish,build,"
            + "hire-soldier,fire-scientist,hire-scientist,fire-engineer,hire-engineer,fire-soldier,hire-soldier,"
            + "staff-off,staff-on,stock,buy,sell,"
            + "research-cancel,research-start,research-order,research-cancel,research-start,"
            + "make-start,make-more,make-less,make-cancel,make-start,"
            + "equip,unequip,loadout,loadout-new,loadout-delete,rename-soldier,"
            + "squad-out,squad-in,squad-rename,"
            + "base,rename-base,build-out,build-out,build-out,move-items,"
            + "craft-disarm,craft-arm,craft-damage,craft-sell,craft-buy,"
            + "region,points,recruit,funding,modal,modal-close,notes,"
            + "run:0.1,run:1,run:4,build,run:8,build-out,build-out,month,notes,"
            + "craft-move,move-soldier,move-scientist,move-engineer,run:2";

        /// <summary>Set by a step that returns null: the second half, run some frames later.</summary>
        internal static Func<World, string> Second;

        internal static Dictionary<string, Func<World, string>> All()
        {
            var d = new Dictionary<string, Func<World, string>>
            {
                { "cash", w => { Player(w).DeltaCash(20000000f); return "ok cash " + Player(w).Cash().Value; } },
                { "speed", Speed },
                // Not in the default list: turns the fix for silent edits off and on, to compare.
                { "marks-off", w => { Replication.InPlaceMarks.Enabled = false; return "ok"; } },
                { "marks-on", w => { Replication.InPlaceMarks.Enabled = true; return "ok"; } },
                { "build", w => Build(w, Bases(w)[0], Arg) },
                { "build-out", BuildOut },
                { "stock", Stock },
                { "build-cancel", w => OnBuilding(w, BuildingStateMachineComponent.States.Constructing, (s, b) => s.CancelBuildingAction(b, false)) },
                { "build-off", w => OnBuilding(w, BuildingStateMachineComponent.States.Enabled, (s, b) => s.DisableBuilding(b, false)) },
                { "build-on", w => OnBuilding(w, BuildingStateMachineComponent.States.Disabled, (s, b) => s.EnableBuilding(b, false)) },
                { "build-demolish", Demolish },
                { "hire-soldier", w => Hire(w, DivisionTypeComponent.Type.Soldier, 2) },
                { "hire-scientist", w => Hire(w, DivisionTypeComponent.Type.Scientist, 3) },
                { "hire-engineer", w => Hire(w, DivisionTypeComponent.Type.Engineer, 3) },
                { "fire-soldier", w => Fire(w, DivisionTypeComponent.Type.Soldier) },
                { "fire-scientist", w => Fire(w, DivisionTypeComponent.Type.Scientist) },
                { "fire-engineer", w => Fire(w, DivisionTypeComponent.Type.Engineer) },
                { "staff-off", w => Staff(w, false) },
                { "staff-on", w => Staff(w, true) },
                { "buy", Buy },
                { "sell", Sell },
                { "research-start", w => Enqueue(w, true) },
                { "research-order", w => QueueOrder(w, true) },
                { "research-cancel", w => Dequeue(w, true) },
                { "make-start", w => Enqueue(w, false) },
                { "make-more", w => MakeQuantity(w, 1f) },
                { "make-less", w => MakeQuantity(w, -1f) },
                { "make-cancel", w => Dequeue(w, false) },
                { "equip", Equip },
                { "unequip", Unequip },
                { "loadout", Loadout },
                { "loadout-new", LoadoutNew },
                { "loadout-delete", LoadoutDelete },
                { "rename-soldier", w => { Entity s = Soldiers(w).FirstOrDefault(); if (s == null) { return "skip no soldier"; } s.AddName("Script Soldier"); return "ok e=" + s.ID; } },
                { "squad-out", SquadOut },
                { "squad-in", SquadIn },
                { "squad-rename", w => { Entity t = Team(w); if (t == null) { return "skip no team"; } t.AddName("Script Squad"); return "ok e=" + t.ID; } },
                { "base", NewBase },
                { "rename-base", w => { Bases(w).Last().AddName("Script Base"); return "ok"; } },
                { "move-soldier", w => MovePeople(w, DivisionTypeComponent.Type.Soldier) },
                { "move-scientist", w => MovePeople(w, DivisionTypeComponent.Type.Scientist) },
                { "move-engineer", w => MovePeople(w, DivisionTypeComponent.Type.Engineer) },
                { "move-items", MoveItems },
                { "craft-buy", CraftBuy },
                { "craft-disarm", w => CraftArm(w, false) },
                { "craft-arm", w => CraftArm(w, true) },
                { "craft-damage", CraftDamage },
                { "craft-move", CraftMove },
                { "craft-sell", CraftSell },
                { "region", Region },
                { "points", w => { Player(w).DeltaOperationPoints(200f); return "ok " + Player(w).OperationPoints().Value; } },
                { "recruit", Recruit },
                { "funding", w => { w.GetSystem<FundingSystem>().GenerateInitialFundingReport(); return "ok"; } },
                { "modal", w => { w.QueueTrigger(StrategyUITriggers.MoveTo, StrategyUIStates.Soldiers); return "ok"; } },
                { "modal-close", w => { w.QueueTrigger(StrategyUITriggers.MoveTo, StrategyUIStates.GeoscapeMain); return "ok"; } },
                { "notes", Notes },
            };
            More(d);
            return d;
        }

        // ---- time ------------------------------------------------------------

        internal static DateTime Now(World w)
        {
            return w.FindAllEntitiesMatching(Matcher.All<Xenonauts.Strategy.Components.MainBase.GeoscapeDateTimeComponent>())
                .First().GeoscapeDateTime().value;
        }

        /// <summary>Closes any pop-up the way its button does, then puts the clock back to full speed.</summary>
        internal static void KeepRunning(World w)
        {
            SkipTalk(w);
            string state = UiState(w);
            if (state != _lastState) { _lastState = state; Log.Info("script:   screen " + state); }
            if (state != "GeoscapeMain" && state != "Geoscape") { w.QueueTrigger(StrategyUITriggers.Hide); }
            if (w.GetSystem<TimeTransitionSystem>().IsPaused()) { w.HandleEvent(TimeControlCommand.Resume(true)); }
            w.HandleEvent(TimeControlCommand.SetSpeedTo(3));
        }

        /// <summary>A waiting conversation or story text holds the clock. Ends it as its skip button does.</summary>
        private static void SkipTalk(World w)
        {
            foreach (object el in w.GetSystem<Xenonauts.Common.UI.Systems.CharacterDialogueSystem>().GetElements())
            {
                var d = el as global::Common.UI.Elements.CharacterDialogueElement;
                if (d != null && d.IsVisible)
                {
                    if (!_talked) { _talked = true; Log.Info("script:   dialogue skipped, and any later one"); }
                    AccessTools.Method(typeof(global::Common.UI.Elements.CharacterDialogueElement), "SkipCharacterDialogue").Invoke(d, null);
                }
            }
            var ink = w.GetSystem<global::Common.Ink.InkSystem>();
            if (ink != null && AccessTools.Field(typeof(global::Common.Ink.InkSystem), "_activeStory").GetValue(ink) != null)
            {
                Log.Info("script:   story ended");
                AccessTools.Method(typeof(global::Common.Ink.InkSystem), "EndStory").Invoke(ink, null);
            }
        }

        private static bool _talked;
        private static string _lastState;

        internal static int BaseCount(World w) { return Bases(w).Count; }

        internal static float Cash(World w) { return Player(w).Cash().Value; }

        internal static string UiState(World w)
        {
            return w.GetSystem<StrategyUISystem>().StateMachine.State.ToString();
        }

        private static string Speed(World w)
        {
            w.HandleEvent(TimeControlCommand.Resume(true));
            w.HandleEvent(TimeControlCommand.SetSpeedTo(2));
            w.HandleEvent(TimeControlCommand.Pause());
            return "ok screen " + UiState(w);
        }

        // ---- lookups ---------------------------------------------------------

        private static Entity Player(World w) { return w.GetPlayer(XenonautsConstants.Players.XENONAUT); }

        /// <summary>The working base first: a new outpost is empty and may reuse a lower number.</summary>
        private static List<Entity> Bases(World w)
        {
            return w.GetSystem<GeoBaseSystem>().GetAliveGeoBases()
                .OrderByDescending(e => e.HasBuildings() ? e.Buildings().Values.Count : 0).ThenBy(e => e.ID).ToList();
        }

        private static IEnumerable<Entity> People(World w, DivisionTypeComponent.Type t)
        {
            var bases = new HashSet<Entity>(Bases(w));
            return w.FindAllEntitiesMatching(Matcher.All<DivisionTypeComponent, AssignedPersonnelOwnerLink>())
                .Where(e => e.DivisionType().value == t && bases.Contains(BaseOf(e))).OrderBy(e => e.ID);
        }

        /// <summary>Only aircraft have a home base link. Staff are listed by the base that houses them.</summary>
        private static Entity BaseOf(Entity person) { return person.AssignedPersonnelOwner().Value; }

        internal static IEnumerable<Entity> Soldiers(World w) { return People(w, DivisionTypeComponent.Type.Soldier); }

        private static IEnumerable<Entity> Craft(World w)
        {
            return w.GetSystem<XenonautAircraftSystem>().GetXenonautAircraft().OrderBy(e => e.ID);
        }

        private static IInventorySlotType Stores { get { object s = MainBaseSlots.Stores(); return (IInventorySlotType)s; } }

        // NameComponent needs an assembly the mod does not reference, so entities are named by their template.
        private static string Name(Entity e)
        {
            string t = e.HasTemplateReference() ? e.TemplateReference().value.ToString() : "?";
            return t.Substring(t.LastIndexOf('/') + 1);
        }

        private static string Why(Result r) { return string.Join("; ", r.RawMessages.Take(2).ToArray()); }

        // ---- buildings -------------------------------------------------------

        private static readonly List<Template> Gone = new List<Template>(); // demolished here, so there is room for one

        /// <summary>A new outpost has no beds and no hangar; people and aircraft can move there once these are finished.</summary>
        private static string BuildOut(World w)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            var has = new HashSet<string>(bases[1].Buildings().Values.Select(Name));
            string why = "";
            foreach (string n in new[] { "access_lift", "generator", "living_quarters", "hangar" })
            {
                if (has.Any(h => h.StartsWith(n, StringComparison.Ordinal))) { continue; }
                string r = n == "access_lift" ? Lift(w, bases[1]) : Build(w, bases[1], n);
                if (r == null || r.StartsWith("ok", StringComparison.Ordinal)) { return r; }
                why += " " + r;
            }
            return "skip" + (why.Length == 0 ? " all there" : why.Replace("FAIL ", ""));
        }

        /// <summary>Where a new base starts. The game's build screen asks for its place and skips the usual rules, like here.</summary>
        private static string Lift(World w, Entity site)
        {
            Entity like = Bases(w)[0].Buildings().Values.FirstOrDefault(b => Name(b).StartsWith("access_lift", StringComparison.Ordinal));
            if (like == null) { return "no access lift to copy"; }
            var grid = site.BuildingGridParameters().value;
            Entity b2 = like.TemplateReference().value.Get().Create(w);
            b2.AddBuildingGrid(site.BuildingGrid().value);
            b2.AddOrientation(OrientationComponent.Orientation.Horizontal);
            w.GetSystem<BuildingsManagementSystem>().ConstructBuilding(site, b2, new Vector3(grid.Width / 2, grid.Depth / 2, 0f), Quaternion.identity, false);
            return "ok " + Name(b2) + " e=" + b2.ID;
        }

        private static string Build(World w, Entity site, string only)
        {
            var sys = w.GetSystem<BuildingsManagementSystem>();
            var grid = site.BuildingGridParameters().value;
            string why = "no template";
            foreach (Template t in Bases(w)[0].Buildings().Values.Where(b => b.HasTemplateReference() && (only == null || Name(b).StartsWith(only, StringComparison.Ordinal)))
                .Select(b => b.TemplateReference().value.Get()).Concat(only == null ? Gone : new List<Template>()).Distinct().ToList())
            {
                // As the build screen does it: a hidden building first, then the click on a slot.
                Entity b = t.Create(w);
                b.AddExcludeFromSerialization();
                b.AddBuildingGrid(site.BuildingGrid().value);
                b.AddOrientation(OrientationComponent.Orientation.Horizontal);
                b.AddPosition(Vector3.zero);
                b.AddRotation(Quaternion.identity);
                bool found = false;
                for (int x = 0; x < grid.Width && !found; x++)
                {
                    for (int y = 0; y < grid.Depth && !found; y++)
                    {
                        var p = new Vector3(x, y, 0f);
                        Result r = Orders.BuildLink.MayPlace(sys, site, b, p, Quaternion.identity);
                        if (r.Failed) { why = Name(b) + ": " + Why(r); continue; }
                        // The player takes a while to click, so the guest never hears of the planned one.
                        found = true;
                        Second = w2 =>
                        {
                            b.RemoveExcludeFromSerialization();
                            sys.ConstructBuilding(site, b, p, Quaternion.identity, false);
                            return "ok " + Name(b) + " e=" + b.ID + " at " + p.x + "," + p.y;
                        };
                    }
                }
                if (found) { return null; }
                w.DeleteEntityImmediately(b.ID);
            }
            return "FAIL nothing can be built (" + why + ")";
        }

        private static string OnBuilding(World w, BuildingStateMachineComponent.States state,
            Action<BuildingsManagementSystem, Entity> act)
        {
            Entity b = Bases(w)[0].Buildings().Values.Where(e => e.BuildingStateMachine().State == state)
                .OrderByDescending(e => e.ID).FirstOrDefault();
            if (b == null) { return "skip no building is " + state; }
            string n = Name(b);
            int id = b.ID;
            act(w.GetSystem<BuildingsManagementSystem>(), b);
            return "ok " + n + " e=" + id;
        }

        private static string Demolish(World w)
        {
            Entity site = Bases(w)[0];
            var sys = w.GetSystem<BuildingsManagementSystem>();
            // Later steps need the laboratory, the workshop, the stores and the beds.
            foreach (Entity b in site.Buildings().Values.OrderByDescending(e => Name(e).StartsWith("radar", StringComparison.Ordinal)).ThenBy(e => e.ID).ToList())
            {
                if (b.BuildingStateMachine().State != BuildingStateMachineComponent.States.Enabled || !(Name(b).StartsWith("radar", StringComparison.Ordinal)
                    || Name(b).StartsWith("generator", StringComparison.Ordinal))) { continue; }
                string n = Name(b);
                int id = b.ID;
                Template t = b.TemplateReference().value.Get();
                if (sys.DemolishBuilding(site, b, false)) { Gone.Add(t); return "ok " + n + " e=" + id; }
            }
            return "skip no building can be demolished";
        }

        // ---- people ----------------------------------------------------------

        private static string Hire(World w, DivisionTypeComponent.Type t, int n)
        {
            Entity b = Bases(w)[0];
            Entity pool = w.GetSystem<HiringPoolSystem>().GetHiringPool(Player(w), t);
            var sys = w.GetSystem<PersonnelManagementSystem>();
            for (; n > 0; n--)
            {
                Result r = sys.CanHire(pool, n, b);
                if (r.Failed && n == 1) { return "skip " + Why(r); }
                if (r.Failed) { continue; }
                w.HandleEvent(t == DivisionTypeComponent.Type.Soldier
                    ? HirePersonnelCommand.FromPoolSpecific(b, pool, pool.AssignedPersonnel().Values.OrderBy(e => e.ID).Take(n).ToArray(), true, false, true)
                    : HirePersonnelCommand.FromPoolGeneric(b, pool, n, true, false, true));
                return "ok " + n;
            }
            return "skip";
        }

        private static string Fire(World w, DivisionTypeComponent.Type t)
        {
            var sys = w.GetSystem<PersonnelManagementSystem>();
            string why = "none";
            foreach (Entity e in People(w, t).Reverse().ToList())
            {
                Result r = sys.CanFire(e);
                if (r.Failed) { why = Why(r); continue; }
                int id = e.ID;
                w.HandleEvent(FirePersonnelCommand.ToPool(BaseOf(e),
                    w.GetSystem<HiringPoolSystem>().GetHiringPool(Player(w), t), new[] { e }));
                return "ok e=" + id;
            }
            return "skip " + why;
        }

        private static string Staff(World w, bool on)
        {
            var sys = w.GetSystem<PersonnelAssignmentSystem>();
            string why = "none";
            foreach (Entity b in Bases(w)[0].Buildings().Values.Where(e => e.HasPersonnelSlots()).OrderBy(e => e.ID).ToList())
            {
                Result r = on ? sys.TryManualAssignPersonnelToBuilding(b) : sys.TryManualUnAssignPersonnelFromBuilding(b);
                // A warning means nothing was done: laboratory and workshop fill their own places.
                if (r.Succeeded && !r.HasWarnings) { return "ok " + Name(b) + " e=" + b.ID; }
                why = Why(r);
            }
            return "skip " + why;
        }

        private static string MovePeople(World w, DivisionTypeComponent.Type t)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            var sys = w.GetSystem<PersonnelManagementSystem>();
            string why = "none";
            foreach (Entity e in People(w, t).Where(p => BaseOf(p) == bases[0]).ToList())
            {
                Result r = sys.CanTransfer(e, bases[0], bases[1]);
                if (r.Failed) { why = Why(r); continue; }
                sys.Transfer(new[] { e }, bases[1]);
                return "ok e=" + e.ID;
            }
            return "skip " + why;
        }

        // ---- trade and stores --------------------------------------------------

        private static string Buy(World w)
        {
            var sys = w.GetSystem<TradingSystem>();
            Entity shop = sys.GetMainShop(), b = Bases(w)[0];
            string why = "nothing on sale";
            // This version of the game refuses every purchase ("Buying items is currently disabled").
            foreach (var item in shop.GetContentsOfInventory().Concat(b.GetInventoryOfSlot(Stores)).Where(e => e.HasTemplateReference())
                .OrderBy(e => e.ID).Select(e => e.TemplateReference().value).ToList())
            {
                Result r = sys.CanBuySlow(b, shop, item, 3);
                if (r.Failed) { why = Why(r); continue; }
                sys.Buy(b, shop, item, 3);
                return "ok 3 " + item;
            }
            return "skip " + why;
        }

        /// <summary>
        /// Not a player action, like "cash": what the base has at the start is endless, and endless
        /// goods cannot be sold. Pays in the materials of the first stackable projects, the way the game
        /// refunds them, and unlocks those projects, so the workshop steps have a quantity to change.
        /// </summary>
        private static string Stock(World w)
        {
            Entity b = Bases(w)[0];
            int paid = 0, opened = 0;
            foreach (Entity p in w.GetSystem<ProjectSystem>().Projects.OrderBy(e => e.ID).ToList())
            {
                if (!p.HasProjectType() || p.ProjectType().value != ProjectType.Engineering().value || !p.HasProjectMeta()
                    || !p.ProjectMeta().Has(ProjectMetaComponent.Type.Stackable) || !p.HasPrerequisites()) { continue; }
                System.Collections.IEnumerable needs = p.Prerequisites();
                var items = global::Artitas.Utils.EnumerableExtensions.FlattenRecursivelyExcept<ItemsPrerequisite>(needs, new[] { typeof(CustomMessagePrerequisite) })
                    .Where(i => i.Consumes && i.Quantity > 0).ToList();
                if (items.Count == 0) { continue; }
                foreach (ItemsPrerequisite i in items) { global::Xenonauts.Strategy.Data.EntityEffects.EntityEffectExtensions.ApplyEffect(global::Xenonauts.Strategy.Data.EntityEffects.Effects.DeltaItem(i.Item, i.Quantity * 6), new object[] { b }); paid++; }
                if (p.IsInUnlockedStateMachine(global::Common.Components.UnlockedStateMachineComponent.States.Locked))
                {
                    p.TriggerUnlockedStateMachine(global::Common.Components.UnlockedStateMachineComponent.Triggers.Unlock);
                    opened++;
                }
                if (paid >= 3) { break; }
            }
            return paid > 0 ? "ok " + paid + " materials, unlocked " + opened : "skip no project takes materials";
        }

        private static string Sell(World w)
        {
            var sys = w.GetSystem<TradingSystem>();
            Entity shop = sys.GetMainShop(), b = Bases(w)[0];
            string why = "empty stores";
            foreach (Entity i in b.GetInventoryOfSlot(Stores).OrderBy(e => e.ID).ToList())
            {
                if (!i.HasTemplateReference()) { continue; }
                // The game's own CanSell checks are not written yet and throw; its sell screen only looks at the amount.
                var item = i.TemplateReference().value;
                if (i.Quantity().IsInfinity() || i.Quantity().Value < 1f) { why = "nothing to spare"; continue; }
                int id = i.ID;
                sys.Sell(Player(w), b, Stores, shop, item, 1, i);
                return "ok e=" + id + " " + item;
            }
            return "skip " + why;
        }

        private static string MoveItems(World w)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            var sys = w.GetSystem<BaseStoresSystem>();
            string why = "empty stores";
            foreach (Entity i in bases[0].GetInventoryOfSlot(Stores).OrderBy(e => e.ID).ToList())
            {
                var l = new List<TTuple<Entity, float>> { new TTuple<Entity, float>(i, 1f) };
                Result r = sys.CanTransfer(l, bases[0], bases[1]);
                if (r.Failed) { why = Why(r); continue; }
                int id = i.ID;
                sys.Transfer(l, bases[0], bases[1]);
                return "ok e=" + id;
            }
            return "skip " + why;
        }

        // ---- projects --------------------------------------------------------

        private static Entity Queue(World w, bool research)
        {
            // Research belongs to the whole organisation, a workshop to its base.
            return research ? Player(w).ProjectQueues().Research() : Bases(w)[0].ProjectQueues().Engineering();
        }

        private static string Enqueue(World w, bool research)
        {
            Entity q = Queue(w, research);
            string why = "no project";
            int added = 0;
            foreach (Entity p in w.GetSystem<ProjectSystem>().Projects
                .OrderByDescending(e => e.HasProjectMeta() && e.ProjectMeta().Has(ProjectMetaComponent.Type.Stackable)).ThenBy(e => e.ID).ToList())
            {
                if (!p.HasProjectType() || p.ProjectType().value != (research ? ProjectType.Research() : ProjectType.Engineering()).value) { continue; }
                // The game starts these itself; they are not on the research screen.
                if (p.HasProjectMeta() && p.ProjectMeta().Has(ProjectMetaComponent.Type.Automatic)) { continue; }
                var c = q.ProjectQueue(); // read again: every order replaces it
                Result r = c.CanEnqueueProjectSlow(q, p);
                if (r.Failed) { if (added == 0) { why = Why(r); } continue; }
                Entity task = c.EnqueueProject(q, p);
                if (task == null) { continue; }
                why = "ok e=" + task.ID + " " + Name(p) + (added > 0 ? " (2)" : "");
                if (++added == 2) { break; }
            }
            return added > 0 ? why : "skip " + why;
        }

        private static string QueueOrder(World w, bool research)
        {
            Entity q = Queue(w, research);
            var c = q.ProjectQueue();
            if (c.Count < 2) { return "skip queue has " + c.Count; }
            bool up = c.MoveProjectTaskUp(q, c[1]);
            return up ? "ok" : "FAIL not moved";
        }

        private static string Dequeue(World w, bool research)
        {
            Entity q = Queue(w, research);
            var c = q.ProjectQueue();
            if (c.Count == 0) { return "skip queue is empty"; }
            Entity t = c[c.Count - 1];
            int id = t.ID;
            return c.DequeueProject(q, t) ? "ok e=" + id : "FAIL not removed";
        }

        private static string MakeQuantity(World w, float d)
        {
            var c = Queue(w, false).ProjectQueue();
            var sys = w.GetSystem<ProjectSystem>();
            foreach (Entity t in c.ToList())
            {
                if (d > 0 ? !sys.CanIncreaseProjectTaskQuantity(t) : !sys.CanDecreaseProjectTaskQuantity(t)) { continue; }
                t.DeltaQuantityMaximum(d); // how many to make; the value is how many are left of them
                return "ok e=" + t.ID + " now " + t.Quantity().Maximum;
            }
            return "skip no task can change (" + c.Count + " queued)";
        }

        // ---- soldiers and squads -----------------------------------------------

        internal static InventoryParameters Params(Entity b)
        {
            Optional<Slot> back = new Slot(b, Stores);
            return ((InventoryParameters)StrategyInventoryParameters.Default.Clone())
                .Set("processItemRequests", true).Set("ignoreItemRequests", true).Set("returnInventory", back);
        }

        private static string Equip(World w)
        {
            Entity b = Bases(w)[0];
            return Put(w, b, Soldiers(w).Where(s => BaseOf(s) == b), Params(b));
        }

        /// <summary>Tries stored items on each slot, as the drop-down on the armoury screen would offer them.</summary>
        private static string Put(World w, Entity b, IEnumerable<Entity> owners, InventoryParameters par)
        {
            var sys = w.GetSystem<StrategyInventorySystem>();
            Entity stores = b.GetSlot(Stores).GetOrDefault();
            if (stores == null) { return "skip no stores"; }
            List<Entity> items = b.GetInventoryOfSlot(Stores).OrderBy(e => e.ID).ToList();
            string why = "no owner";
            foreach (Entity o in owners.ToList())
            {
                foreach (Entity slot in o.InventorySlots().Values.OrderBy(e => e.ID).ToList())
                {
                    Entity had = slot.HasInventory() ? slot.Inventory().Values.FirstOrDefault() : null;
                    foreach (Entity i in items)
                    {
                        if (had != null && had.HasTemplateReference() && i.HasTemplateReference()
                            && had.TemplateReference().value.Equals(i.TemplateReference().value)) { continue; }
                        Result r = sys.TryAddOrSwap(slot, had == null ? Optional<Entity>.None : new Optional<Entity>(had), stores, i,
                            true, par, Optional<PositionData>.None, Prerequisite.Types.All, true);
                        if (r.Succeeded) { return "ok owner e=" + o.ID + " slot e=" + slot.ID + " item e=" + i.ID; }
                        why = Why(r);
                    }
                }
            }
            return "skip " + items.Count + " items, " + why;
        }

        private static string TakeOff(World w, Entity b, IEnumerable<Entity> owners, InventoryParameters par)
        {
            var sys = w.GetSystem<StrategyInventorySystem>();
            Entity stores = b.GetSlot(Stores).GetOrDefault();
            if (stores == null) { return "skip no stores"; }
            string why = "nothing worn";
            foreach (Entity o in owners.ToList())
            {
                foreach (Entity slot in o.InventorySlots().Values.OrderByDescending(e => e.ID).ToList())
                {
                    Entity had = slot.HasInventory() ? slot.Inventory().Values.FirstOrDefault() : null;
                    if (had == null) { continue; }
                    // As a right click on it in the armoury.
                    Result r = sys.CanRemoveFromSlot(slot, had, par, false, null, Prerequisite.Types.All, true);
                    if (r.Succeeded)
                    {
                        int id = had.ID;
                        sys.RemoveFromSlot(slot, had, par);
                        sys.ReturnItemToInventory(b, Stores, had);
                        return "ok owner e=" + o.ID + " item e=" + id;
                    }
                    why = Why(r);
                }
            }
            return "skip " + why;
        }

        private static string Unequip(World w)
        {
            Entity b = Bases(w)[0];
            return TakeOff(w, b, Soldiers(w).Where(s => BaseOf(s) == b), Params(b));
        }

        private static string Loadout(World w)
        {
            var sys = w.GetSystem<global::Strategy.Systems.LoadoutProfileSystem>();
            Entity b = Bases(w)[0];
            foreach (Entity s in Soldiers(w).ToList())
            {
                if (sys.CanPlayerChangeActorsLoadoutProfile(s).Failed) { continue; }
                foreach (Entity p in sys.GetLoadoutProfiles().OrderBy(e => e.ID).ToList())
                {
                    if (s.HasAssignedLoadoutProfile() && s.AssignedLoadoutProfile().Value == p) { continue; }
                    if (!sys.CanAssignLoadoutProfileToFast(p, s)) { continue; }
                    sys.TryAssignLoadoutProfileAndApply(s, p, new Slot(b, Stores), false, true);
                    return "ok soldier e=" + s.ID + " profile " + Name(p);
                }
            }
            return "skip no profile fits";
        }

        private static Entity _profile;

        private static string LoadoutNew(World w)
        {
            Entity s = Soldiers(w).FirstOrDefault();
            if (s == null) { return "skip no soldier"; }
            _profile = w.GetSystem<global::Strategy.Systems.LoadoutProfileSystem>().CreateLoadoutProfile(s);
            _profile.AddName("Script Loadout");
            return "ok e=" + _profile.ID;
        }

        private static string LoadoutDelete(World w)
        {
            if (_profile == null || _profile.IsDisposed) { return "skip no profile"; }
            w.GetSystem<global::Strategy.Systems.LoadoutProfileSystem>().DeleteLoadoutProfile(_profile);
            return "ok";
        }

        private static Entity Team(World w)
        {
            return w.GetSystem<StrikeTeamSystem>().GetXenonautStrikeTeams(Bases(w)[0]).OrderBy(e => e.ID).FirstOrDefault();
        }

        private static string SquadOut(World w)
        {
            Entity t = Team(w);
            if (t == null) { return "skip no team"; }
            Entity s = StrikeTeamSystem.GetMembersOfStrikeTeam(t).OrderBy(e => e.ID).FirstOrDefault();
            if (s == null) { return "skip empty team"; }
            w.GetSystem<StrikeTeamSystem>().UnAssignActorFromStrikeTeam(s, Bases(w)[0], Stores, true, true);
            return "ok e=" + s.ID;
        }

        private static string SquadIn(World w)
        {
            Entity t = Team(w);
            if (t == null) { return "skip no team"; }
            Entity slot = StrikeTeamSystem.GetEmptyStrikeTeamSlot(t).GetOrDefault();
            if (slot == null) { return "skip full team"; }
            var sys = w.GetSystem<StrikeTeamSystem>();
            Entity s = Soldiers(w).FirstOrDefault(e => StrikeTeamSystem.GetStrikeTeamOfActor(e).IsNone
                && sys.CanAssignActorToStrikeTeamSlot(t, slot, e));
            if (s == null) { return "skip nobody free"; }
            sys.AssignActorToStrikeTeamSlot(s, slot, Bases(w)[0], Stores, true, true);
            return "ok e=" + s.ID;
        }

        // ---- bases -----------------------------------------------------------

        private static string NewBase(World w)
        {
            var sys = w.GetSystem<GeoBaseSystem>();
            foreach (Entity c in w.FindAllEntitiesMatching(
                Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>()).OrderBy(e => e.ID).ToList())
            {
                Vector3 p = c.Position().value;
                if (sys.CanBuildGeoBaseHere(p, false).Failed) { continue; }
                return "ok e=" + sys.BuildGeoBase("Script Outpost", p).ID;
            }
            return "FAIL no place for a base";
        }

        // ---- aircraft --------------------------------------------------------

        private static string CraftBuy(World w)
        {
            var sys = w.GetSystem<XenonautAircraftSystem>();
            Entity hangar;
            try { hangar = sys.GetEmptyHangarInGeoBase(Bases(w)[0]); }
            catch (Exception) { return "skip no empty hangar"; }
            string why = "nothing on offer";
            foreach (var t in w.GetSystem<CampaignLogicSystem>().Campaign.AircraftRequisition().ToList())
            {
                Entity a = sys.GenerateAircraft(Player(w), t.Get());
                Result r = sys.CanRequisitionAircraft(Player(w), hangar, a);
                if (r.Failed) { why = Why(r); w.DeleteEntityImmediately(a.ID); continue; }
                sys.RequisitionAircraft(Player(w), hangar, a, false, true);
                return "ok " + Name(a) + " e=" + a.ID;
            }
            return "skip " + why;
        }

        private static string CraftArm(World w, bool on)
        {
            Entity b = Bases(w)[0];
            var owners = Craft(w).Where(a => a.AircraftStateMachine().State == AircraftStateMachineComponent.States.Grounded);
            InventoryParameters par = AircraftInventorySystem.CalculateInventoryParameters(b, false);
            return on ? Put(w, b, owners, par) : TakeOff(w, b, owners, par);
        }

        private static string CraftDamage(World w)
        {
            Entity a = Craft(w).FirstOrDefault(e => e.HasHitPoints());
            if (a == null) { return "skip no aircraft"; }
            a.DeltaHitPoints(-0.4f * a.HitPoints().Value);
            return "ok e=" + a.ID + " hp " + a.HitPoints().Value;
        }

        private static string CraftMove(World w)
        {
            List<Entity> bases = Bases(w);
            if (bases.Count < 2) { return "skip one base only"; }
            var sys = w.GetSystem<XenonautAircraftSystem>();
            string why = "none";
            foreach (Entity a in Craft(w).ToList())
            {
                var l = new List<Entity> { a };
                Result r = sys.CanRelocateAircraft(l);
                if (r.Failed) { why = Why(r); continue; }
                try { sys.GetEmptyHangarInGeoBase(bases[1]); } catch (Exception) { return "skip no hangar there"; }
                sys.RelocateAircraft(l, bases[1]);
                return "ok e=" + a.ID;
            }
            return "skip " + why;
        }

        private static string CraftSell(World w)
        {
            var sys = w.GetSystem<XenonautAircraftSystem>();
            string why = "none";
            foreach (Entity a in Craft(w).Reverse().ToList())
            {
                Result r = sys.CanDisbandAircraftSlow(a);
                if (r.Failed) { why = Why(r); continue; }
                int id = a.ID;
                sys.DisbandAircraft(Player(w), w.GetSystem<TradingSystem>().GetMainShop(), a, Bases(w)[0], Stores, true);
                return "ok e=" + id;
            }
            return "skip " + why;
        }

        // ---- world state and pop-ups -------------------------------------------

        private static string Region(World w)
        {
            Entity g = w.GetSystem<RegionalRelationsSystem>().GetActivePoliticalGeoRegions().OrderBy(e => e.ID).First();
            g.DeltaRegionalRelations(-7f);
            return "ok e=" + g.ID + " relations " + g.RegionalRelations().Value;
        }

        private static string Recruit(World w)
        {
            var sys = w.GetSystem<RegionalSupportersSystem>();
            foreach (Entity g in w.GetSystem<RegionalRelationsSystem>().GetActivePoliticalGeoRegions().OrderBy(e => e.ID).ToList())
            {
                if (!g.HasRegionalSupporters()) { continue; }
                foreach (Entity s in g.RegionalSupporters().Values.OrderBy(e => e.ID).ToList())
                {
                    if (!sys.CanRecruitSupporterFast(s, Prerequisite.Types.All)) { continue; }
                    sys.RecruitSupporter(s);
                    return "ok e=" + s.ID;
                }
            }
            return "skip nobody to recruit";
        }

        private static string Notes(World w)
        {
            int n = 0;
            foreach (Entity e in w.FindAllEntitiesMatching(Matcher.All<NotificationStateMachineComponent>()).ToList())
            {
                if (e.NotificationStateMachine().State == NotificationStateMachineComponent.States.Archived) { continue; }
                e.TriggerNotificationStateMachine(NotificationStateMachineComponent.Triggers.Archive);
                if (++n == 5) { break; }
            }
            return n > 0 ? "ok " + n : "skip none";
        }
    }
}
#endif
