// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Artitas;
using Common.Boards;
using Xenonauts;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Factories;
using Xenonauts.GroundCombat.Systems;

/// <summary>
/// Moves items between a soldier and the ground with the mod's own BattlePack, in a real world of the game with the
/// game's own inventory rules, without starting the game. PackCheck.exe &lt;X2Coop.dll&gt; &lt;the game's Managed folder&gt;.
/// Only the items' prices are made up: the real ones sit in the game's asset files.
/// </summary>
internal static partial class PackCheck
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const float Price = 6f;
    private static string _managed;
    private static int _bad, _done;

    private static int Main(string[] a)
    {
        _managed = a[1];
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string f = Path.Combine(_managed, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(f) ? Assembly.LoadFrom(f) : null;
        };
        StandIns(Environment.GetEnvironmentVariable("HOOK_CHECK_STAND_INS"));
        try { Run(Path.GetFullPath(a[0])); Sync(Path.GetFullPath(a[0])); Battle(Path.GetFullPath(a[0])); Screens(); Hands(); AircraftClicks(); Air(); Scenarios(); BattleTexts(); Inputs(); Net(); Holding(Path.GetFullPath(a[0])); }
        catch (Exception ex) { _bad++; Console.WriteLine("FAIL pack: " + (ex.InnerException ?? ex)); }
        Console.WriteLine("pack checks " + _done + ", failed " + _bad);
        return _bad == 0 ? 0 : 1;
    }

    [DllImport("mono-2.0-bdwgc.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void mono_add_internal_call(string name, IntPtr code);

    /// <summary>As in HookCheck: Unity's engine functions exist only inside the game.</summary>
    private static void StandIns(string pointers)
    {
        string[] p = pointers.Split(',');
        IntPtr nothing = new IntPtr(long.Parse(p[0])), text = new IntPtr(long.Parse(p[1]));
        foreach (string f in Directory.GetFiles(_managed, "UnityEngine*.dll"))
        {
            Type[] types;
            try { types = Assembly.LoadFrom(f).GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            foreach (Type t in types)
            {
                foreach (MethodInfo m in t.GetMethods(Any | BindingFlags.DeclaredOnly))
                {
                    if ((m.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) == 0) { continue; }
                    mono_add_internal_call(t.FullName.Replace('+', '/') + "::" + m.Name, m.ReturnType == typeof(string) ? text : nothing);
                }
            }
        }
    }

    /// <summary>The game reads these lists from its asset files; the names are in its code.</summary>
    private static void SlotNames(Type t)
    {
        var all = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(t));
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            if (m.ReturnType == t && m.GetParameters().Length == 0 && m.Name != "None" && m.Name != "All") { all.Add(m.Invoke(null, null)); }
        }
        FieldInfo values = null;
        for (Type b = t; b != null && values == null; b = b.BaseType) { values = b.GetField("_values", Any); }
        values.SetValue(null, all);
    }

    /// <summary>One of the game's Template.CreateX, with nothing or zero for whatever is not named.</summary>
    private static Template Make(string what, Dictionary<string, object> given)
    {
        MethodInfo m = typeof(Template).GetMethods(Any).First(x => x.Name == what);
        return (Template)m.Invoke(null, m.GetParameters().Select(p =>
        {
            object v;
            if (given.TryGetValue(p.Name, out v)) { return v; }
            if (p.ParameterType == typeof(string)) { return p.Name; }
            if (p.ParameterType.IsValueType) { return Activator.CreateInstance(p.ParameterType); }
            return p.ParameterType.IsAbstract || p.ParameterType.GetConstructor(Type.EmptyTypes) == null ? null : Activator.CreateInstance(p.ParameterType);
        }).ToArray());
    }

    private static void Check(string what, bool ok, string saw)
    {
        _done++;
        if (!ok) { _bad++; Console.WriteLine("FAIL pack: " + what + " - " + saw); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string dll)
    {
        typeof(Common.Constants).GetMethod("set_MainThread", Any).Invoke(null, new object[] { System.Threading.Thread.CurrentThread });
        SlotNames(typeof(CombatantSlots));
        SlotNames(typeof(ContainerSlots));
        SlotNames(typeof(FirearmSlots));

        World w = new GlobalWorldConfiguration().Build();
        var packs = new GCInventorySystem();
        w.RegisterSystem(new CampaignLogicSystem());
        w.RegisterSystem(packs);
        w.Initialize(0);
        Make("CreateCampaign", new Dictionary<string, object>()).Create(w);

        // A heap has the game's Ground slot; the hands hold one thing each.
        Entity heap = Template.CreateItemContainer("heap").Create(w);
        heap.LinkToInventorySlots(Template.CreateInventorySlot(ContainerSlots.Ground()).Create(w));
        Entity soldier = w.CreateEntity();
        soldier.AddTimeUnits(0f, 50f, 60f);
        var kinds = new IInventorySlotType[] { CombatantSlots.Primary(), CombatantSlots.Secondary(), CombatantSlots.Belt(), CombatantSlots.Backpack() };
        var names = new[] { "hand", "other", "belt", "pack" };
        var slot = new Dictionary<string, Entity>();
        for (int i = 0; i < 4; i++)
        {
            slot[names[i]] = (i < 2 ? Template.CreateInventorySlotWithSize(1f, kinds[i]) : Template.CreateInventorySlot(kinds[i])).Create(w);
        }
        soldier.LinkToInventorySlots(slot.Values.ToArray());

        Action<Entity> price = e =>
        {
            var c = new InventoryMovementStrategyComponent();
            c.Add(new InventoryMovementStrategyComponent.ItemTransferCost { source = AnyItemTransferCostTarget.Default, target = AnyItemTransferCostTarget.Default, cost = Price });
            e.AddInventoryMovementStrategy(c);
        };
        var fits = new List<IInventorySlotType>(kinds) { ContainerSlots.Ground() };
        Func<string, Entity> item = name =>
        {
            Entity e = Template.CreateItem(name, inventorySlotType: fits).Create(w);
            price(e);
            return e;
        };

        Type pack = Assembly.LoadFrom(dll).GetType("X2Coop.Battle.BattlePack", true);
        MethodInfo check = pack.GetMethod("Check", Any), shift = pack.GetMethod("Shift", Any), placeOf = pack.GetMethod("PlaceOf", Any), cost = pack.GetMethod("Cost", Any);
        Func<Entity, string> place = e => (string)placeOf.Invoke(null, new object[] { soldier, heap, e }) ?? "nowhere";
        Action<string, Entity, string, string, string, float> move = (what, e, to, answer, ends, paid) =>
        {
            float before = soldier.TimeUnits().Value, said = (float)cost.Invoke(null, new object[] { soldier, heap, e, to });
            string got = check.Invoke(null, new object[] { soldier, heap, e, to }).ToString();
            if (got == "None") { got = shift.Invoke(null, new object[] { w, packs, soldier, heap, e, to, string.Empty }).ToString(); }
            float spent = before - soldier.TimeUnits().Value;
            Check(what, got == answer && place(e) == ends && Math.Abs(spent - paid) < 0.01f && (got != "Done" || Math.Abs(said - paid) < 0.01f)
                && !soldier.HasInventoryMovementTracking() && packs.ActiveSoldier == null && packs.GroundContainer == null,
                got + ", now " + place(e) + ", said " + said + ", spent " + spent + ", tracker left " + soldier.HasInventoryMovementTracking());
        };

        Entity gun = item("gun"), kit = item("kit"), far = item("far");
        gun.LinkToCarrier(slot["hand"]);
        kit.LinkToCarrier(slot["belt"]);
        move("drop from the hand", gun, "ground", "Done", "ground", Price);
        move("pick up into the backpack", gun, "pack", "Done", "pack", Price);
        move("already there", gun, "pack", "AlreadySo", "pack", 0f);
        move("belt to hand", kit, "hand", "Done", "hand", Price);
        move("a hand holds one thing", gun, "hand", "NoRoom", "pack", 0f);
        move("the other hand is free", gun, "other", "Done", "other", Price);
        move("an item that lies elsewhere", far, "hand", "ItemGone", "nowhere", 0f);
        move("nothing to unload", gun, "unload", "NoSuchMode", "other", 0f);
        soldier.AddTimeUnits(0f, Price - 1f, 60f);
        move("too little time", gun, "ground", "NotEnoughTime", "other", 0f);
        soldier.AddTimeUnits(0f, 50f, 60f);

        Entity rifle = Make("CreateFirearm", new Dictionary<string, object> { { "name", "rifle" } }).Create(w);
        rifle.AddInventorySlotType(kinds[0], kinds[1], kinds[2], kinds[3], ContainerSlots.Ground());
        rifle.AddGCItemMeta(GCItemMetaComponent.Type.Reloadable);
        price(rifle);
        Entity chamber = Template.CreateInventorySlot(FirearmSlots.Ammo()).Create(w), magazine = item("magazine");
        rifle.LinkToInventorySlots(chamber);
        rifle.LinkToCarrier(slot["pack"]);
        magazine.LinkToCarrier(chamber);
        magazine.LinkToLoadedWeapon(rifle);
        Check("the rifle is loaded", rifle.HasLoadedAmmo(), "no magazine");
        move("unload the rifle", rifle, "unload", "Done", "pack", 0f);
        Check("the magazine is on the belt", place(magazine) == "belt" && !rifle.HasLoadedAmmo(), place(magazine) + ", loaded " + rifle.HasLoadedAmmo());
    }
}
