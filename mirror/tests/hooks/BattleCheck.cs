// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using Artitas;
using Artitas.Events;
using Artitas.Systems;
using Artitas.Utils;
using Common.Boards.System;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Common.Components.Item;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Factories;
using Xenonauts.GroundCombat.Systems;

/// <summary>
/// What a battle does all the time, done in the host's world, by the game's own code where that needs no screen.
/// Everything between the two worlds is the mod's: noticing the change, queue, packing, the bytes, reading them,
/// the firewall and applying. Only the network itself is a list here. After every step the mod's own comparison
/// of two whole worlds must find nothing, and the guest must see the step itself.
/// </summary>
internal static partial class PackCheck
{
    private static readonly List<byte[]> Wire = new List<byte[]>();
    private static readonly List<string> Got = new List<string>(); // "SetComponent 12 Shots", as it came out of the bytes
    private static readonly HashSet<string> Known = new HashSet<string>(); // differences told already: each step answers for its own
    private static readonly Guid Talk = Guid.NewGuid();
    private static Assembly _mod;
    private static object _runner;
    private static readonly List<string> Kinds = new List<string>(); // the messages of the last step

    private static bool Yes(ref bool __result) { __result = true; return false; }
    private static bool Zero(ref int __result) { __result = 0; return false; }
    private static bool Packet(ref int __result) { __result = 1200; return false; }
    private static bool Post(byte[] data, int offset, int length, ref bool __result)
    {
        Wire.Add(data.Skip(offset).Take(length).ToArray());
        __result = true;
        return false;
    }

    private static Type Mod(string name) { return _mod.GetTypes().First(t => t.Name == name); }
    private static object Do(string type, string method, params object[] with) { return Mod(type).GetMethods(Any).First(m => m.Name == method && m.GetParameters().Length == with.Length).Invoke(null, with); }
    private static object Of(object o, string name) { return AccessTools.Field(o.GetType(), name).GetValue(o); }
    private static object See(string type, string name)
    {
        PropertyInfo p = Mod(type).GetProperty(name, Any);
        return p != null ? p.GetValue(null, null) : Mod(type).GetField(name, Any).GetValue(null);
    }

    /// <summary>One frame of the host, as Runner.LateUpdate has it.</summary>
    private static void Frame()
    {
        Do("ReplicationSource", "FlushFrame");
        Do("DeltaSender", "Consume", _runner);
    }

    /// <summary>The host sends until nothing waits; the guest reads the bytes in that order and applies them.</summary>
    private static void Carry() { Send(); Deliver(Wire); }

    private static void Send()
    {
        Wire.Clear();
        Frame();
        for (int i = 0; i < 100 && ((Wire.Count == 0 && i < 6) || (int)See("DeltaSender", "HashVisiblePending") > 0); i++) { Thread.Sleep(20); Frame(); }
    }

    private static void Deliver(IEnumerable<byte[]> wire)
    {
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any);
        object off = mode.GetValue(null);
        mode.SetValue(null, Enum.Parse(mode.FieldType, "Active"));
        try
        {
            Got.Clear();
            Kinds.Clear();
            foreach (byte[] bytes in wire)
            {
                var a = new object[] { bytes, Talk, null };
                if (!(bool)Mod("MsgCodec").GetMethods(Any).First(m => m.Name == "TryDecode" && m.GetParameters().Length == 3).Invoke(null, a)) { Said.Add("unreadable message"); continue; }
                Kinds.Add(a[2].GetType().Name);
                foreach (object op in (Array)Of(a[2], "Ops")) { Got.Add(Of(op, "Kind") + " " + Of(op, "EntityId") + " " + ((string)Of(op, "ComponentType") ?? "").Split('.').Last()); }
                Do("DeltaSink", Kinds.Last() == "PosDeltaMsg" ? "OnPosDelta" : "OnDelta", a[2]);
            }
            Do("StateApplier", "Tick");
            for (int i = 0; i < 400 && (int)See("StateApplier", "PendingMsgs") > 0; i++) { Do("StateApplier", "Tick"); }
        }
        finally { mode.SetValue(null, off); }
    }

    /// <summary>What the mod's own comparison finds different between the two worlds and did not find before, or nothing.</summary>
    private static string Differ()
    {
        object map = See("StateApplier", "Map");
        object h = Do("WorldHash", "Compute", _host, null, _host.GetSystem<ArtitasSerializationSystem>().Serializer);
        object g = Do("WorldHash", "Compute", _guest, map, Do("WorldHash", "GuestSerializer", map));
        if (!(bool)Of(h, "Ok") || !(bool)Of(g, "Ok")) { return "not compared: " + Of(h, "Error") + Of(g, "Error"); }
        Func<object, Dictionary<string, string>> items = r => ((IEnumerable)Of(r, "ItemList")).Cast<object>().ToDictionary(i => Of(i, "EntityId") + " " + Of(i, "TypeName"), i => (string)Of(i, "Canon"));
        Dictionary<string, string> a = items(h), b = items(g);
        var bad = a.Keys.Union(b.Keys).Where(k => !a.ContainsKey(k) || !b.ContainsKey(k) || a[k] != b[k])
            .Select(k => k + ": host " + (a.ContainsKey(k) ? a[k] : "has none") + ", guest " + (b.ContainsKey(k) ? b[k] : "has none")).ToList();
        if ((int)Of(g, "SkippedGuestLocal") != 0) { bad.Insert(0, Of(g, "SkippedGuestLocal") + " entities only the guest has"); }
        foreach (string n in new[] { "FailedOps", "Faults" }) { if ((long)See("StateApplier", n) != 0) { bad.Insert(0, n + " " + See("StateApplier", n)); } }
        if ((int)Of(h, "SerFailures") + (int)Of(g, "SerFailures") != 0) { bad.Insert(0, "values that could not be compared"); }
        bad.RemoveAll(x => !Known.Add(x));
        return bad.Count == 0 ? "" : bad.Count + " differ: " + string.Join("; ", bad.Take(3).ToArray()) + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray());
    }

    private static Entity Twin(Entity e)
    {
        object map = See("StateApplier", "Map");
        int id = (int)AccessTools.Method(map.GetType(), "GuestIdLive").Invoke(map, new object[] { e.ID });
        return id < 0 ? null : _guest.EntityManager.GetEntity(id);
    }

    private static void Battle(string dll)
    {
        _mod = Assembly.LoadFrom(dll);
        var h = new Harmony("battle-check");
        Func<string, HarmonyMethod> mine = n => new HarmonyMethod(typeof(PackCheck).GetMethod(n, Any));
        Type net = Mod("NetTransport");
        h.Unpatch(AccessTools.Method(Mod("DeltaSender"), "EmitReliable"), HarmonyPatchType.Prefix, "sync-check");
        h.Patch(AccessTools.PropertyGetter(net, "IsRunning"), mine("Yes"));
        h.Patch(AccessTools.Method(net, "QueuedBytes"), mine("Zero"));
        h.Patch(AccessTools.Method(net, "MaxSinglePacketSize"), mine("Packet"));
        h.Patch(net.GetMethods(Any).First(m => m.Name == "Send" && m.GetParameters().Length == 6), mine("Post"));
        // The firewall is attached already, by Sync: a second one would take the first one's changes for strays.
        _runner = FormatterServices.GetUninitializedObject(Mod("Runner"));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(_runner, (IntPtr)1); // or it counts as destroyed
        AccessTools.Field(_runner.GetType(), "_sessionId").SetValue(_runner, Talk);
        AccessTools.PropertySetter(_runner.GetType(), "Transport").Invoke(_runner, new[] { FormatterServices.GetUninitializedObject(net) });
        Do("StateApplier", "Reset");
        Do("DeltaSink", "Reset");
        Do("ReplicationSource", "Reset");
        Do("DeltaSender", "Reset", "battle check");

        ActionSystem acts = new ActionSystem();
        Side host = Build(acts, new GCWeaponSystem()), guest = Build(new ActionSystem(), new GCWeaponSystem());
        Fighter a = Arm(host), b = Arm(guest);
        _host = host.World;
        _guest = guest.World;
        MethodInfo placeOf = Mod("BattlePack").GetMethod("PlaceOf", Any);
        Func<Entity, string> place = e => (string)placeOf.Invoke(null, new object[] { guest.Soldier, guest.Heap, Twin(e) }) ?? "nowhere";
        Func<string, object, object, string> want = (what, got, wanted) => Equals(got, wanted) ? "" : what + " is " + got + ", not " + wanted + "; ";
        Action<string, Action, Func<string>> step = (what, act, sees) =>
        {
            Said.Clear();
            act();
            Carry();
            string no;
            try { no = sees(); } catch (Exception ex) { no = ex.ToString(); }
            Check("battle, " + what, no == "", no + "arrived: " + string.Join(", ", Got.Take(12).ToArray()) + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));
            string d = Differ();
            Check("battle, " + what + ": both worlds are the same", d == "", d);
        };
        Action<Action[]> oneTick = all =>
        {
            ((System.Diagnostics.Stopwatch)See("DeltaSender", "_tickWatch")).Restart();
            foreach (Action x in all) { x(); Frame(); }
        };
        Func<Entity, string, int> ops = (e, type) => Got.Count(g => g == "SetComponent " + e.ID + " " + type || g == "RemoveComponent " + e.ID + " " + type);

        Carry();
        string begin = Differ();
        Check("battle, both worlds begin the same", begin == "", begin);
        for (int i = 0; i < 3; i++) { guest.World.CreateEntity().AddExcludeFromSerialization(); } // from here on the two number differently

        Entity made = null;
        step("an item is made and put in the pack", () => { made = Clip(host, "made", 30f); made.LinkToCarrier(a.Pack); },
            () => want("place", place(made), "pack") + want("name", Twin(made).Name().value, "made") + want("shots", Twin(made).Shots().Value, 30f) + want("same number", Twin(made).ID == made.ID, false));
        step("an item is made and moved on in one tick", () => oneTick(new Action[] { () => { made = Clip(host, "moved", 30f); }, () => made.LinkToCarrier(a.Belt), () => made.LinkToCarrier(a.Hand) }),
            () => want("place", place(made), "hand") + want("carrier changes", ops(made, "CarrierLink"), 1));
        step("a shot", () => { a.Full.DeltaShots(-1f); host.Soldier.DeltaTimeUnits(-12f); },
            () => want("shots", b.Full.Shots().Value, 29f) + want("time", guest.Soldier.TimeUnits().Value, 38f));
        step("a wound", () => host.Soldier.DeltaHitPoints(-17f), () => want("health", guest.Soldier.HitPoints().Value, 43f));
        step("five shots in one tick", () => oneTick(Enumerable.Repeat<Action>(() => { a.Full.DeltaShots(-1f); host.Soldier.DeltaTimeUnits(-2f); host.Soldier.DeltaHitPoints(-1f); }, 5).ToArray()),
            () => want("shots", b.Full.Shots().Value, 24f) + want("time", guest.Soldier.TimeUnits().Value, 28f) + want("health", guest.Soldier.HitPoints().Value, 38f) + want("changes sent", ops(a.Full, "Shots"), 1));
        step("put on and taken off in one tick", () => oneTick(new Action[] { () => host.Soldier.AddInventoryMovementTracking(new InventoryMovementTrackingComponent()), () => host.Soldier.RemoveInventoryMovementTracking() }),
            () => want("tracker", guest.Soldier.HasInventoryMovementTracking(), false));
        step("taken off and put on in one tick", () => oneTick(new Action[] { () => host.Soldier.RemoveHitPoints(), () => host.Soldier.AddHitPoints(0f, 21f, 55f) }),
            () => want("health", guest.Soldier.HitPoints().Value, 21f) + want("most", guest.Soldier.HitPoints().Maximum, 55f));
        step("made and used up in one tick", () => oneTick(new Action[] { () => { made = Clip(host, "short", 1f); made.LinkToCarrier(a.Belt); }, () => made.Delete() }),
            () => want("told of it", Got.Any(g => g.EndsWith("Entity " + made.ID + " ")), false));

        // Smoke, fire, a grenade on the ground: the guest's game makes the object on the screen itself, from an earlier value
        // of the same tick. The host's own cannot travel and arrives empty. A name stands in for the prefab, which needs the screen.
        var shown = (GameObject)FormatterServices.GetUninitializedObject(typeof(GameObject));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(shown, (IntPtr)1); // or it counts as destroyed
        guest.World.RegisterFamily(Matcher.All<Common.Components.NameComponent>(), "makes the object", true).EntityAdd(e => { if (e.Name().value == "smoke") { e.AddGameObject(shown, true); } });
        Entity smoke = null;
        step("a thing with a picture is made", () => { smoke = _host.CreateEntity(); smoke.AddName("smoke"); smoke.AddGameObject((GameObject)FormatterServices.GetUninitializedObject(typeof(GameObject)), true); },
            () => want("the guest's own picture", ReferenceEquals(Twin(smoke).GameObject().value, shown), true) + want("sent", ops(smoke, "GameObjectComponent"), 1));
        step("its picture is taken away", () => smoke.RemoveGameObject(), () => want("picture", Twin(smoke).HasGameObject(), false));

        // Orders as the mod gives them to the game, and the game's own acts carrying them out.
        Type orders = Mod("BattleOrders"), jobType = orders.GetNestedType("Job", Any), orderType = Mod("BattleOrder");
        AccessTools.Field(orders, "_world").SetValue(null, _host);
        object job = Activator.CreateInstance(jobType, true);
        AccessTools.Field(jobType, "Soldier").SetValue(job, host.Soldier);
        Action<EntityActParameters> run = p => Do("BattleOrders", "Run", job, p, false);
        Func<string> play = () =>
        {
            var act = (Act)AccessTools.Field(jobType, "Act").GetValue(job);
            for (int i = 0; i < 20; i++) { acts.LateUpdate(new LateUpdateEvent()); acts.Update(new DeltaTimeEvent(0.5f)); }
            return act == null ? "no act" : act.Status + " " + act.StopDescription;
        };
        string did = null;
        Entity used = b.Empty;
        step("reload: the empty magazine goes, the full one comes", () => { run(new ReloadWeaponActParameters(host.Soldier, a.Rifle, a.Full)); did = play(); },
            () => want("the game", did, "Success ") + want("loaded", b.Rifle.HasLoadedAmmo() ? b.Rifle.LoadedAmmo().Value.ID : -1, b.Full.ID) + want("in the rifle", b.Full.Carrier().Value.ID, b.Chamber.ID)
                + want("old one alive", _guest.EntityManager.IsAlive(used.ID), false) + want("in the chamber", b.Chamber.Inventory().Count(), 1) + want("time", guest.Soldier.TimeUnits().Value, 24f));
        step("the last item of a slot is used up", () => host.Kit.Delete(),
            () => want("alive", _guest.EntityManager.IsAlive(guest.Kit.ID), false) + want("left on the belt", b.Belt.HasInventory() ? b.Belt.Inventory().Count() : 0, 0));
        step("an item to use up", () => { made = Clip(host, "old", 9f); made.LinkToCarrier(a.Belt); }, () => want("place", place(made), "belt"));
        bool again = false;
        step("a used up item's number goes to a new one in the same tick", () =>
        {
            int id = made.ID;
            made.Delete();
            for (int i = 0; i < 50 && !again; i++) { made = Clip(host, "new", 8f); made.LinkToCarrier(a.Pack); again = made.ID == id; }
        }, () => want("used again", again, true) + want("place", place(made), "pack") + want("name", Twin(made).Name().value, "new") + want("shots", Twin(made).Shots().Value, 8f));

        step("two things swap places in one tick", () => oneTick(new Action[] { () => { made.LinkToCarrier(a.Hand); host.Gun.LinkToCarrier(a.Pack); }, () => { made.LinkToCarrier(a.Belt); }, () => made.LinkToCarrier(a.Hand) }),
            () => want("the new one", place(made), "hand") + want("the gun", place(host.Gun), "pack"));

        // Many at once: more than one message can hold, applied as one.
        const int Crowd = 120;
        var many = new List<Entity>();
        step("many items are made in one tick", () => { for (int i = 0; i < Crowd; i++) { many.Add(Clip(host, "crowd " + i, i % 25)); many[i].LinkToCarrier(i % 2 == 0 ? a.Pack : a.Belt); } },
            () => want("right", many.Where((e, i) => Twin(e) != null && Twin(e).Shots().Value == i % 25 && place(e) == (i % 2 == 0 ? "pack" : "belt")).Count(), Crowd) + want("in one message", Kinds.Count < 2, false));
        step("half of them go, the others change and move, in one tick", () => { for (int i = 0; i < Crowd; i++) { if (i % 2 == 0) { many[i].Delete(); } else { many[i].DeltaShots(1f); many[i].LinkToCarrier(a.Hand); } } },
            () => want("right", many.Where((e, i) => i % 2 == 0 ? Twin(e) == null : Twin(e) != null && Twin(e).Shots().Value == i % 25 + 1 && place(e) == "hand").Count(), Crowd)
                + want("in the pack", b.Pack.Inventory().Count(), a.Pack.Inventory().Count()));

        // Where something stands travels on a lane of its own, where a packet may overtake another.
        byte[] late = null;
        step("a unit stands somewhere", () => host.Soldier.AddPosition(new Vector3(1f, 0f, 1f)), () => want("place", guest.Soldier.HasPosition() ? guest.Soldier.Position().value.x : -1f, 1f));
        step("it moves on", () => { late = Wire[0]; host.Soldier.AddPosition(new Vector3(2f, 0f, 1f)); }, () => want("place", guest.Soldier.Position().value.x, 2f) + want("sent as", string.Join(" ", Kinds.ToArray()), "PosDeltaMsg"));
        Deliver(new[] { late });
        Check("battle, an old packet comes late", guest.Soldier.Position().value.x == 2f, "back at " + guest.Soldier.Position().value.x);

        // The heap at a soldier's feet, made for one thing and gone with it.
        step("a heap is made and filled in one tick", () =>
        {
            host.Heap = Template.CreateItemContainer("heap").Create(_host);
            host.Heap.LinkToInventorySlots(Template.CreateInventorySlot(ContainerSlots.Ground()).Create(_host));
            host.Gun.LinkToCarrier(host.Heap.InventorySlots().First());
        }, () => { guest.Heap = Twin(host.Heap); return want("place", place(host.Gun), "ground"); });
        step("the last thing is taken from the heap", () => { host.Gun.LinkToCarrier(a.Hand); GCInventorySystem.CloseGroundContainer(host.Heap); },
            () => want("place", place(host.Gun), "hand") + want("heap here", host.Heap.IsAlive(), false) + want("heap there", guest.Heap.IsAlive(), false));

        // Leaving the battle, where the game offers it.
        var can = (GCCombatantMetaComponent.Type)orders.GetField("CanExtract", Any).GetRawConstantValue();
        Check("battle, a soldier outside the zone may not leave", Do("BattleOrders", "Extract", job).ToString() == "NotAble", "it may");
        step("a soldier steps into the zone", () => host.Soldier.AddGCCombatantMeta(host.Soldier.GCCombatantMeta().value | GCCombatantMetaComponent.Type.Extractable), () => want("may leave", guest.Soldier.GCCombatantMeta().Has(can), true));
        step("a soldier leaves the battle", () => { did = Do("BattleOrders", "Extract", job) + ", "; did += play(); },
            () => want("the game", did, "None, Success ") + want("on the board", guest.Soldier.IsMemberOfOnBoard(), false) + want("commanded", guest.Soldier.HasController() || guest.Soldier.HasSelector(), false) + want("alive", guest.Soldier.IsAlive(), true));

        // A walk that the guest breaks off.
        object walk = Order(orderType, "Move", 7L), stop = Order(orderType, "Stop", 7L), other = Order(orderType, "Stop", 8L);
        AccessTools.Field(jobType, "Order").SetValue(job, walk);
        AccessTools.Field(orders, "_job").SetValue(null, job);
        run(new Walking(host.Soldier));
        acts.LateUpdate(new LateUpdateEvent());
        var going = (Act)AccessTools.Field(jobType, "Act").GetValue(job);
        Func<string> later = () => { for (int i = 0; i < 4; i++) { acts.Update(new DeltaTimeEvent(0.1f)); } return going == null ? "no act" : going.Status + (going.UserInitiatedStop ? " by the player" : ""); };
        string status = later();
        Check("battle, a walk runs", status == "Active", status);
        Do("BattleOrders", "StopWalk", other);
        status = later();
        Check("battle, a stop meant for another walk does nothing", status == "Active", status);
        Do("BattleOrders", "StopWalk", stop);
        status = later();
        Check("battle, a stopped walk ends", status == "Interrupted by the player", status);
        AccessTools.Field(orders, "_job").SetValue(null, null);

        // A unit goes for good, with its slots and all that is in them.
        used = guest.Soldier;
        byte[][] slow = null;
        step("a unit is removed with all it carries", () => { host.Soldier.AddPosition(new Vector3(3f, 0f, 1f)); Send(); slow = Wire.ToArray(); GCInventorySystem.DeleteInventory(host.Soldier); },
            () => want("alive", used.IsAlive(), false) + want("rifle", b.Rifle.IsAlive(), a.Rifle.IsAlive()) + want("magazine", b.Full.IsAlive(), a.Full.IsAlive()) + want("rifle here", a.Rifle.IsAlive(), false));
        Deliver(slow);
        string rest = Differ();
        Check("battle, its last position arrives after that", rest == "" && slow.Length == 1, rest + slow.Length + " packets");
        AccessTools.Field(orders, "_world").SetValue(null, null);
    }

    private static object Order(Type type, string action, long number)
    {
        object o = Activator.CreateInstance(type, true);
        FieldInfo what = AccessTools.Field(type, "Action");
        what.SetValue(o, Enum.Parse(what.FieldType, action));
        AccessTools.Field(type, "Sequence").SetValue(o, number);
        return o;
    }

    /// <summary>Stands in for the game's walk, which needs the map: goes on until it is told to stop.</summary>
    private sealed class Walking : EntityActParameters
    {
        internal Walking(Entity who) : base(who) { }
        public override Act CreateAct(EntityActCommand origin, Optional<Act> parent) { return new Walk(origin, Actor, parent); }

        private sealed class Walk : Act
        {
            internal Walk(EntityActCommand origin, Entity who, Optional<Act> parent) : base(parent, origin, who) { }
            protected override ActStatus UpdateActive(float deltaTime) { ActStatus end; return HasTerminationRequest(out end) ? end : ActStatus.Active; }
        }
    }

    private sealed class Fighter { internal Entity Hand, Belt, Pack, Rifle, Chamber, Empty, Full, Player; }

    private static Entity Clip(Side s, string name, float shots)
    {
        Entity e = Template.CreateItem(name, inventorySlotType: new List<IInventorySlotType> { CombatantSlots.Primary(), CombatantSlots.Belt(), CombatantSlots.Backpack(), ContainerSlots.Ground(), FirearmSlots.Ammo() }).Create(s.World);
        e.AddShots(0f, shots, 30f);
        return e;
    }

    /// <summary>What the soldier of Build() needs for a fight: health, a player who commands it, a rifle with an empty magazine and a full one.</summary>
    private static Fighter Arm(Side s)
    {
        World w = s.World;
        Entity[] slots = s.Soldier.InventorySlots().ToArray();
        var f = new Fighter { Hand = slots[0], Belt = slots[2], Pack = slots[3], Player = w.CreateEntity() };
        s.Soldier.AddHitPoints(0f, 60f, 60f);
        s.Soldier.JoinCombatants();
        s.Soldier.JoinOnBoard();
        s.Soldier.LinkToController(f.Player);
        s.Soldier.LinkToSelector(f.Player);
        s.Soldier.AddGCCombatantMeta(GCCombatantMetaComponent.Type.Move | GCCombatantMetaComponent.Type.Turn);
        s.Soldier.AddGameObject((GameObject)FormatterServices.GetUninitializedObject(typeof(GameObject)), false);
        f.Rifle = Make("CreateFirearm", new Dictionary<string, object> { { "name", "rifle" } }).Create(w);
        f.Rifle.AddInventorySlotType(CombatantSlots.Primary(), CombatantSlots.Backpack());
        f.Rifle.AddGCItemMeta(GCItemMetaComponent.Type.Reloadable);
        f.Rifle.AddReloadCost(4f);
        f.Chamber = Template.CreateInventorySlot(FirearmSlots.Ammo()).Create(w);
        f.Rifle.LinkToInventorySlots(f.Chamber);
        f.Rifle.LinkToCarrier(f.Pack);
        f.Empty = Clip(s, "magazine", 0f);
        f.Empty.LinkToCarrier(f.Chamber);
        f.Empty.LinkToLoadedWeapon(f.Rifle);
        f.Full = Clip(s, "magazine", 30f);
        f.Full.LinkToCarrier(f.Belt);
        return f;
    }
}
