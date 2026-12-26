// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using Artitas;
using Artitas.Systems;
using HarmonyLib;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Systems;

/// <summary>
/// Two worlds in one process: what BattlePack does in the host's goes through the mod's own capture, packing and
/// applying into the guest's, and both must then hold the same things in the same places.
/// </summary>
internal static partial class PackCheck
{
    private sealed class Side
    {
        internal World World;
        internal GCInventorySystem Packs;
        internal Entity Soldier, Heap, Gun, Kit;
    }

    private static World _host, _guest;
    private static readonly List<object> Sent = new List<object>();
    private static readonly List<string> Said = new List<string>();

    private static bool HostWorld(ref World __result) { __result = _host; return false; }
    private static bool GuestWorld(ref World __result) { __result = _guest; return false; }
    private static bool Keep(IEnumerable ops) { Sent.AddRange(ops.Cast<object>()); return false; }
    private static bool Hear(string level, string message) { if (level != "INFO") { Said.Add(level + " " + message); } return false; }

    /// <summary>The same steps in the same order, so both worlds number everything alike, as after a transferred save.</summary>
    private static Side Build(params EventSystem[] more)
    {
        var s = new Side { World = new GlobalWorldConfiguration().Build(), Packs = new GCInventorySystem() };
        World w = s.World;
        w.RegisterSystem(new EntityListenerSystem());
        w.RegisterSystem(new Common.Serialization.CommonSerializationSystem());
        w.RegisterSystem(new CampaignLogicSystem());
        w.RegisterSystem(s.Packs);
        foreach (EventSystem x in more) { w.RegisterSystem(x); }
        w.Initialize(0);
        Make("CreateCampaign", new Dictionary<string, object>()).Create(w);
        s.Heap = Template.CreateItemContainer("heap").Create(w);
        s.Heap.LinkToInventorySlots(Template.CreateInventorySlot(ContainerSlots.Ground()).Create(w));
        s.Soldier = w.CreateEntity();
        s.Soldier.AddTimeUnits(0f, 50f, 60f);
        var kinds = new IInventorySlotType[] { CombatantSlots.Primary(), CombatantSlots.Secondary(), CombatantSlots.Belt(), CombatantSlots.Backpack() };
        Entity[] slots = kinds.Select(k => Template.CreateInventorySlot(k).Create(w)).ToArray();
        s.Soldier.LinkToInventorySlots(slots);
        var fits = new List<IInventorySlotType>(kinds) { ContainerSlots.Ground() };
        s.Gun = Template.CreateItem("gun", inventorySlotType: fits).Create(w);
        s.Kit = Template.CreateItem("kit", inventorySlotType: fits).Create(w);
        foreach (Entity e in new[] { s.Gun, s.Kit })
        {
            var c = new InventoryMovementStrategyComponent();
            c.Add(new InventoryMovementStrategyComponent.ItemTransferCost { source = AnyItemTransferCostTarget.Default, target = AnyItemTransferCostTarget.Default, cost = Price });
            e.AddInventoryMovementStrategy(c);
        }
        s.Gun.LinkToCarrier(slots[0]);
        s.Kit.LinkToCarrier(slots[2]);
        return s;
    }

    private static void Sync(string dll)
    {
        Assembly mod = Assembly.LoadFrom(dll);
        Func<string, Type> type = n => mod.GetTypes().First(t => t.Name == n);
        Type sender = type("DeltaSender"), source = type("ReplicationSource"), applier = type("StateApplier"), pack = type("BattlePack"), state = type("MirrorState");
        var h = new Harmony("sync-check");
        Func<string, HarmonyMethod> mine = n => new HarmonyMethod(typeof(PackCheck).GetMethod(n, Any));
        h.Patch(AccessTools.PropertyGetter(type("BattleWatch"), "SourceWorld"), mine("HostWorld"));
        h.Patch(AccessTools.PropertyGetter(type("SaveReceiver"), "MirrorWorld"), mine("GuestWorld"));
        h.Patch(AccessTools.Method(sender, "EmitReliable"), mine("Keep"));
        foreach (MethodInfo m in type("Log").GetMethods(Any).Where(x => x.GetParameters().Length == 2 && x.GetParameters()[0].Name == "level" && x.GetParameters()[1].Name == "message")) { h.Patch(m, mine("Hear")); }

        Side host = Build(), guest = Build();
        _host = host.World;
        _guest = guest.World;
        // Two numbers that are free in the save, as those of the rings and labels the host's game does not save.
        foreach (Side s in new[] { host, guest }) { Entity[] free = { s.World.CreateEntity(), s.World.CreateEntity() }; s.World.CreateEntity(); foreach (Entity e in free) { e.Delete(); } }
        Check("both worlds number alike", host.Gun.ID == guest.Gun.ID && host.Soldier.ID == guest.Soldier.ID, host.Gun.ID + " and " + guest.Gun.ID);
        AccessTools.Field(type("SessionHost"), "_guestPeerId").SetValue(null, 1);
        source.GetMethod("Apply", Any).Invoke(null, new object[] { h });
        object runner = FormatterServices.GetUninitializedObject(type("Runner"));
        FieldInfo mode = state.GetField("Mode", Any);
        object off = mode.GetValue(null), active = Enum.Parse(mode.FieldType, "Active");
        long seq = 0;

        Action carry = () =>
        {
            Sent.Clear();
            source.GetMethod("FlushFrame", Any).Invoke(null, null);
            sender.GetMethod("EnsureSerializer", Any).Invoke(null, new object[] { _host });
            sender.GetMethod("FoldFrameOps", Any).Invoke(null, new object[] { _host });
            for (int i = 0; i < 6 && (i == 0 || (int)sender.GetProperty("HashVisiblePending", Any).GetValue(null, null) > 0); i++) { Thread.Sleep(120); sender.GetMethod("PumpEmitTick", Any).Invoke(null, new[] { runner, (object)(long)Environment.TickCount }); }
            Type opType = type("DeltaOp"), msgType = type("StateDeltaMsg");
            Array ops = Array.CreateInstance(opType, Sent.Count);
            for (int i = 0; i < Sent.Count; i++) { ops.SetValue(Sent[i], i); }
            object msg = Activator.CreateInstance(msgType, true);
            msgType.GetField("SessionId", Any).SetValue(msg, Guid.NewGuid());
            msgType.GetField("Seq", Any).SetValue(msg, ++seq);
            msgType.GetField("Ops", Any).SetValue(msg, ops);
            mode.SetValue(null, active);
            try
            {
                applier.GetMethod("Enqueue", Any).Invoke(null, new[] { msg });
                for (int i = 0; i < 4; i++) { applier.GetMethod("Tick", Any).Invoke(null, null); }
            }
            finally { mode.SetValue(null, off); }
        };
        Func<Side, string> look = s => string.Join(" ", new[] { s.Gun, s.Kit }.Select(e =>
            (string)pack.GetMethod("PlaceOf", Any).Invoke(null, new object[] { s.Soldier, s.Heap, e }) ?? "nowhere").ToArray())
            + " time " + s.Soldier.TimeUnits().Value + " tracker " + s.Soldier.HasInventoryMovementTracking();
        Action<string> same = what => Check(what, look(host) == look(guest), "host: " + look(host) + "; guest: " + look(guest) + "; " + Sent.Count + " changes; " + string.Join(" | ", Said.Take(3).ToArray()));

        mode.SetValue(null, active);
        applier.GetMethod("Tick", Any).Invoke(null, null);
        mode.SetValue(null, off);
        carry();
        same("nothing moved yet");
        MethodInfo shift = pack.GetMethod("Shift", Any);
        Action<string, Entity, string> move = (what, e, to) =>
        {
            Said.Clear();
            string got = shift.Invoke(null, new object[] { host.World, host.Packs, host.Soldier, host.Heap, e, to, string.Empty }).ToString();
            Check(what, got == "Done", got);
            carry();
            Check(what + ": something is sent", Sent.Count > 0, "nothing");
            same(what + ": the guest has the same");
        };
        move("drop", host.Gun, "ground");
        move("pick up", host.Gun, "pack");
        move("belt to other hand", host.Kit, "other");

        // The guest's screen asks to hear of changes, also while another change is being made: a click on a soldier is one.
        type("MirrorFirewall").GetMethod("Apply", Any).Invoke(null, new object[] { h });
        int heard = 0;
        bool asked = false;
        mode.SetValue(null, active);
        try
        {
            typeof(World).GetMethod("PushMutationDelayStack", Any).Invoke(guest.World, null);
            guest.Soldier.RegisterComponentUpdate<Xenonauts.Common.Stats.TimeUnits>((e, was, now) => heard++, false);
            asked = true;
            typeof(World).GetMethod("PopAndHandleMutationDelayStack", Any).Invoke(guest.World, null);
        }
        finally { mode.SetValue(null, off); }
        host.Soldier.AddTimeUnits(0f, 21f, 60f);
        carry();
        Check("the guest's screen hears of changes it asked for in the middle of another", asked && heard > 0, "asked " + asked + ", heard " + heard);

        // What the guest's game makes by itself (a ring under a soldier) it may take away again, but nothing of the host's.
        bool gone = false, kept = false;
        mode.SetValue(null, active);
        try
        {
            Entity ring = guest.World.CreateEntity();
            ring.Delete();
            gone = !ring.IsAlive();
            guest.Kit.Delete();
            kept = guest.Kit.IsAlive();
        }
        finally { mode.SetValue(null, off); }
        Check("the guest takes away what it made by itself", gone, "it stayed");
        Check("the guest cannot take away what is the host's", kept, "it went");

        // Both games take the same free numbers for something of their own. The host's must not land on the guest's.
        Func<int> theirs = () => guest.World.EntityManager.FindAliveEntities().Count(e => e.HasName() && e.Name().value == "of the host");
        Entity ringOfGuest, own;
        mode.SetValue(null, active);
        try { ringOfGuest = guest.World.CreateEntity(); own = guest.World.CreateEntity(); }
        finally { mode.SetValue(null, off); }
        Entity unsaved = null, thing = null;
        for (int i = 0; i < 100 && (unsaved == null || thing == null); i++)
        {
            Entity e = host.World.CreateEntity();
            if (e.ID == ringOfGuest.ID) { unsaved = e; } else if (e.ID == own.ID) { thing = e; }
        }
        Check("both games use the same free numbers", unsaved != null && thing != null, "the guest's " + ringOfGuest.ID + " and " + own.ID);
        if (unsaved == null || thing == null) { return; }
        unsaved.AddExcludeFromSerialization();
        carry();
        unsaved.Delete();
        carry();
        Check("the host's own ring goes, the guest's with the same number stays", ringOfGuest.IsAlive(), "it went");
        thing.AddName("of the host");
        carry();
        Check("a new thing of the host's does not land on the guest's own", !own.HasName() && theirs() == 1, "named " + own.HasName() + ", things " + theirs());
        gone = false;
        mode.SetValue(null, active);
        try { own.Delete(); gone = !own.IsAlive(); }
        finally { mode.SetValue(null, off); }
        Check("the guest still takes its own away, and the host's stays", gone && theirs() == 1, "gone " + gone + ", things " + theirs());
        // A blast effect of the host's ends by itself on both PCs: the guest's end is refused, the host's word takes it away.
        mode.SetValue(null, active);
        try { foreach (Entity e in guest.World.EntityManager.FindAliveEntities().Where(e => e.HasName() && e.Name().value == "of the host").ToList()) { e.Delete(); } }
        finally { mode.SetValue(null, off); }
        kept = theirs() == 1;
        thing.Delete();
        carry();
        Check("what ends on the host's side goes on the guest's, though the guest was refused", kept && theirs() == 0, "refused " + kept + ", things " + theirs());

        // The game keeps replaced values for the next one it needs. A refused change must not hand over a value still in use:
        // the next refused change would then write on the thing before it.
        Entity[] things = { guest.Gun, guest.Kit, guest.Soldier };
        Func<string> names = () => string.Join(", ", things.Select(e => e.Name().value).ToArray());
        Func<string> times = () => guest.Soldier.TimeUnits().Value + "/" + guest.Soldier.TimeUnits().Maximum;
        foreach (Entity e in things) { if (!e.HasName()) { e.AddName("thing " + e.ID); } }
        string called = names(), had = times();
        mode.SetValue(null, active);
        try
        {
            foreach (string s in new[] { "first", "second" }) { foreach (Entity e in things) { e.AddName(s + " " + e.ID); } }
            guest.Soldier.AddTimeUnits(0f, 3f, 9f);
            guest.Soldier.AddTimeUnits(0f, 4f, 9f);
        }
        finally { mode.SetValue(null, off); }
        Check("a refused change changes nothing, also not at the next one", names() == called && times() == had, called + " -> " + names() + "; " + had + " -> " + times());

        // The host's own pack screen keeps its sums on the soldier while it is open.
        host.Soldier.AddInventoryMovementTracking(new InventoryMovementTrackingComponent());
        carry();
        same("the host opens a pack");
        host.Soldier.RemoveInventoryMovementTracking();
        carry();
        same("the host closes it");
        _mod = mod;
        Timelines(host.World, guest.World, carry);
        Fights(host.World, guest.World, carry);
        Copies(host.World, guest.World, host.Soldier, host.Kit, carry);
    }
}
