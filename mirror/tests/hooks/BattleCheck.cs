// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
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
        Alone(orders);
        BattleHands(orders);
        AccessTools.Field(orders, "_world").SetValue(null, null);
    }

    /// <summary>A guest who leaves the battle, comes back, or cannot load it: who waits for whom on the host.</summary>
    private static void Alone(Type orders)
    {
        Type watch = Mod("BattleWatch");
        Action<string, object> set = (field, value) => AccessTools.Field(watch, field).SetValue(null, value);
        object vote = AccessTools.Field(orders, "Vote").GetValue(null);
        Action waits = () => AccessTools.Method(vote.GetType(), "SetHost").Invoke(vote, new object[] { true });
        Action sent = () => { set("_battle", new WeakReference<World>(_host)); foreach (string f in new[] { "_asked", "_open", "_offered" }) { set(f, true); } waits(); };
        Func<string> now = () => (See("BattleWatch", "Blind") + " " + See("BattleWatch", "Left") + " " + AccessTools.PropertyGetter(vote.GetType(), "Host").Invoke(vote, null)).Replace("True", "yes").Replace("False", "no");
        Action<string, string> check = (what, wanted) => Check("battle, " + what, now() == wanted && Said.Count == 0, "blind, left, host waits: " + now() + ", not " + wanted + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));

        Said.Clear();
        Do("BattleWatch", "Reset");
        sent();
        Do("BattleWatch", "GuestLeft");
        check("a guest who left the map before it is still waited for", "no no yes");
        Do("BattleWatch", "NoteShown");
        check("a guest who sees the battle", "no no yes");
        Do("BattleWatch", "GuestLeft");
        check("a guest who quits from it: nobody waits, the host's End turn is taken back", "yes yes no");
        Check("battle, nothing is sent to a guest who left", !(bool)See("BattleWatch", "Open") && !(bool)See("BattleWatch", "Asked"), "the stream is open");
        Do("BattleWatch", "Reset");
        set("_battle", new WeakReference<World>(_host));
        check("the host loads a save of the battle: the guest has still left", "yes yes no");
        Do("BattleWatch", "TakeResync");
        check("the guest asks to come back", "no no no");
        sent();
        Do("BattleWatch", "NoteShown");
        check("it is back, and the host waits for it again", "no no yes");
        Do("BattleWatch", "NoteFailed", "test");
        Said.RemoveAll(s => s.Contains("can not see this battle")); // meant
        check("a copy that fails: nobody waits, the host's End turn is taken back", "yes no no");
        Asks(set);
        Turns(orders, set, waits);
        Do("BattleWatch", "Reset");
        check("the next battle", "no no no");
        Quits("GroundCombatWorld", false, "the host forgets the request of a guest who quits from the battle, so must the guest");
        Quits("StrategyWorld", true, "the host still answers the request of a guest who quits from the map");
        Asks();
    }

    /// <summary>When the guest gets another copy of a battle it could not load, or left: by its Reload button, by its game's own requests, by itself.</summary>
    private static void Asks()
    {
        const int guest = 7;
        Type watch = Mod("BattleWatch"), session = Mod("SessionHost"), request = Mod("ResyncReqMsg");
        Action<string, object> set = (field, value) => AccessTools.Field(watch, field).SetValue(null, value);
        FieldInfo runner = AccessTools.Field(session, "_runner"), seat = AccessTools.Field(session, "_guestPeerId"), map = AccessTools.Field(Mod("ScreenGuard"), "_strategy"), reason = AccessTools.Field(request, "Reason");
        object runnerWas = runner.GetValue(null), seatWas = seat.GetValue(null), mapWas = map.GetValue(null);
        World geo = new GlobalWorldConfiguration().Build();
        geo.Name = "StrategyWorld";
        var h = new Harmony("asks-check");
        Func<string, HarmonyMethod> mine = n => new HarmonyMethod(typeof(PackCheck).GetMethod(n, Any));
        h.Patch(AccessTools.Method(watch, "Ready"), mine("Yes")); // it asks the game's screens
        h.Patch(AccessTools.Method(watch, "Round"), mine("Zero"));
        h.Patch(AccessTools.Method(Mod("SaveStreamer"), "QueueOnAccept"), mine("Reached"));
        Action<string> asks = why =>
        {
            ((Queue<long>)Of(See("SessionHost", "_saveRequests"), "_at")).Clear(); // only so many a minute
            object m = Activator.CreateInstance(request, true);
            reason.SetValue(m, Enum.Parse(reason.FieldType, why));
            Do("SessionHost", "HandleResyncReq", guest, m);
        };
        Action<string, bool> gets = (what, wanted) =>
        {
            _reached = 0;
            Do("BattleWatch", "Tick", _runner);
            Check("battle, " + what, _reached == (wanted ? 1 : 0) && Said.Count == 0, (_reached == 0 ? "no copy goes out" : "a copy goes out") + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));
        };
        Action fails = () => { Do("BattleWatch", "NoteFailed", "test"); Said.RemoveAll(s => s.Contains("can not see this battle")); }; // meant
        Action opens = () => set("_battle", new WeakReference<World>(_host)), closes = () => Do("BattleWatch", "Reset");
        Action sees = () => { set("_open", true); Do("BattleWatch", "NoteShown"); };
        Func<int> notices = () => _host.QueuedEvents.OfType<Common.UI.Toasts.ShowToastCommand>().Count();
        try
        {
            runner.SetValue(null, _runner);
            seat.SetValue(null, guest);
            closes();
            opens();
            gets("the guest gets a copy", true);
            fails();
            gets("a copy that failed is not sent again in the same round", false);
            asks("SaveLoadFailed");
            gets("nor because the guest's game asks by itself", false);
            asks("ManualRequest");
            gets("the guest presses Reload map after a failed copy: one more, at once", true);
            fails();
            gets("and only one", false);
            asks("ManualRequest");
            gets("a third one", true);
            fails();
            asks("SaveLoadFailed");
            gets("three copies have failed: no more by itself", false);
            asks("ManualRequest");
            gets("three copies have failed, and the guest presses Reload map", true);
            fails();
            gets("and again only one", false);

            // The host loads a save of the battle: for a while it has no battle at all.
            closes();
            opens();
            gets("the battle from the save", true);
            sees();
            closes();
            Do("BattleWatch", "GuestLeft");
            opens();
            gets("a guest who quits while the host loads a save of the battle is left in its menu", false);
            asks("ManualRequest");
            gets("until it presses Reload map", true);
            sees();
            closes();
            opens();
            int told = notices();
            Do("BattleWatch", "GuestLeft");
            Check("battle, a battle that is still being set up takes no notice", notices() == told, notices() - told + " more");
            gets("the same when the new battle is there but not ready", false);
            closes();
            asks("SaveLoadFailed");
            opens();
            gets("a request the guest's game makes by itself does not bring it back", false);
            closes();
            asks("ManualRequest");
            opens();
            gets("Reload map pressed while the host loads: the guest gets the battle when it is there", true);

            // The map ends all that.
            sees();
            closes();
            map.SetValue(null, new WeakReference<World>(geo));
            Do("BattleWatch", "Tick", _runner);
            map.SetValue(null, null);
            opens();
            Do("BattleWatch", "GuestLeft");
            gets("a guest who quits from the map or an older battle is still brought into the next one", true);
        }
        finally
        {
            h.UnpatchAll("asks-check");
            closes();
            set("_left", false);
            set("_seen", false);
            map.SetValue(null, mapWas);
            seat.SetValue(null, seatWas);
            runner.SetValue(null, runnerWas);
            GC.KeepAlive(geo);
        }
    }

    /// <summary>A battle that failed to load for the last time: "Reload map" gets another copy, a request of the guest's own game does not.</summary>
    private static void Asks(Action<string, object> set)
    {
        FieldInfo runner = AccessTools.Field(Mod("SessionHost"), "_runner");
        object before = runner.GetValue(null);
        runner.SetValue(null, _runner);
        Func<string, string> ask = why =>
        {
            set("_failed", 3);
            object msg = Activator.CreateInstance(Mod("ResyncReqMsg"), true);
            FieldInfo reason = AccessTools.Field(msg.GetType(), "Reason");
            reason.SetValue(msg, Enum.Parse(reason.FieldType, why));
            Do("SessionHost", "HandleResyncReq", See("SessionHost", "GuestPeerId"), msg);
            return "failed " + See("BattleWatch", "_failed") + ", not in it " + See("BattleWatch", "Blind");
        };
        try
        {
            foreach (string own in new[] { "SaveLoadFailed", "HostRequested" })
            {
                string so = ask(own);
                Check("battle, a copy that always fails is not asked for by the game itself: " + own, so == "failed 3, not in it True", so);
            }
            string now = ask("ManualRequest");
            Check("battle, Reload map gets another copy of a battle that failed to load", now == "failed 2, not in it True", now); // one more try, and the host goes on alone until it is on its way
        }
        finally { runner.SetValue(null, before); set("_failed", 1); }

        // The firewall asks when the guest's copy keeps failing. The host must not take that for the player.
        var h = new Harmony("ask-check");
        h.Patch(AccessTools.Method(Mod("SessionClient"), "RequestResync", new[] { Mod("ResyncReason"), typeof(string) }), new HarmonyMethod(typeof(PackCheck).GetMethod("TakeReason", Any)));
        FieldInfo hits = Mod("MirrorFirewall").GetField("ExceptionHits", Any), last = Mod("MirrorFirewall").GetField("_hitsAtLastResync", Any), news = Mod("MirrorFirewall").GetField("_pendingHits", Any);
        object[] was = { hits.GetValue(null), last.GetValue(null) };
        try
        {
            _reason = "none";
            hits.SetValue(null, 50);
            news.SetValue(null, 50);
            Do("MirrorFirewall", "Tick");
            Check("battle, a request of the firewall is not the player's", _reason == "HostRequested", _reason);
        }
        finally
        {
            hits.SetValue(null, was[0]);
            last.SetValue(null, was[1]);
            h.UnpatchAll("ask-check");
            Said.RemoveAll(s => s.Contains("firewall:")); // meant
        }
    }

    private static string _reason;
    private static bool TakeReason(object __0, ref bool __result) { _reason = __0.ToString(); __result = false; return false; }

    /// <summary>The host waits for the friend and then takes the command away, or the friend is gone. And who may still come into the battle.</summary>
    private static void Turns(Type orders, Action<string, object> set, Action waits)
    {
        object choices = Mod("BattleSwitches").GetField("Choices", Any).GetValue(null);
        FieldInfo role = AccessTools.Field(Mod("NetTransport"), "_role"), world = AccessTools.Field(orders, "_world"), seat = Mod("SessionHost").GetField("_guestPeerId", Any);
        object wire = AccessTools.PropertyGetter(_runner.GetType(), "Transport").Invoke(_runner, null), alone = role.GetValue(wire), friend = seat.GetValue(null), battle = world.GetValue(null);
        Action<bool> command = on => AccessTools.Method(choices.GetType(), "SetCommand").Invoke(choices, new object[] { on });
        var h = new Harmony("turn-check");
        h.Patch(AccessTools.Method(orders, "BattleWorld"), new HarmonyMethod(typeof(PackCheck).GetMethod("HostWorld", Any)));
        Func<string> told = () =>
        {
            world.SetValue(null, _host);
            AccessTools.Field(orders, "_session").SetValue(null, Talk);
            waits();
            int before = _host.QueuedEvents.Count;
            Do("BattleOrders", "HostTick", _runner, 0f);
            var toast = _host.QueuedEvents.Count > before ? _host.QueuedEvents.Last() as Common.UI.Toasts.ShowToastCommand : null;
            return toast == null ? "nothing" : toast.Message;
        };
        try
        {
            role.SetValue(wire, Enum.Parse(role.FieldType, "Host"));
            command(false);
            string kept = told();
            command(true);
            seat.SetValue(null, -1);
            string gone = told();
            Check("battle, a friend who lost the command is not called gone", kept.StartsWith("Your friend no longer commands") && gone.StartsWith("Your friend is out of the battle"), kept + " / " + gone);
        }
        finally
        {
            h.UnpatchAll("turn-check");
            command(true);
            seat.SetValue(null, friend);
            role.SetValue(wire, alone);
            world.SetValue(null, battle);
            Do("BattleOrders", "HostReady", false);
        }

        bool during = (bool)See("BattleWatch", "Joinable");
        Entity mission = _host.CreateEntity();
        mission.TagAs(GroundCombatConstants.MISSION_CONCLUDING_TAG, false);
        bool after = (bool)See("BattleWatch", "Joinable");
        mission.Delete();
        Check("battle, a friend gets into it until the mission is over", during && !after, "during " + during + ", after " + after);
    }

    /// <summary>The guest asks for a fresh copy and quits to its main menu before that comes.</summary>
    private static void Quits(string world, bool stillAsked, string what)
    {
        World copy = new GlobalWorldConfiguration().Build();
        copy.Name = world; // as the game names it
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any), mirror = AccessTools.Field(Mod("SaveReceiver"), "_mirrorWorld");
        object before = mode.GetValue(null);
        mode.SetValue(null, Enum.Parse(mode.FieldType, "Active"));
        mirror.SetValue(null, new WeakReference<World>(copy));
        Do("SessionClient", "NoteResyncSent");
        Do("SaveReceiver", "DetachMirror", "test");
        Check("battle, " + what, (bool)See("SessionClient", "ResyncRequestInFlight") == stillAsked && mode.GetValue(null).ToString() == "Detached",
            "asked " + See("SessionClient", "ResyncRequestInFlight") + ", " + mode.GetValue(null));
        AccessTools.Field(Mod("SessionClient"), "_resyncOutstanding").SetValue(null, false);
        mode.SetValue(null, before);
        Said.RemoveAll(s => s.Contains("detached")); // meant
        GC.KeepAlive(copy);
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
