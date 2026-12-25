// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Artitas;
using Common.DataStructures;
using HarmonyLib;
using Xenonauts.Strategy.UI;

/// <summary>The game's own aircraft buttons on the guest: what goes to the host for a click, with the hooks as the mod attaches them.</summary>
internal static partial class PackCheck
{
    private static readonly List<object> Orders = new List<object>();

    private static bool TakeOrder(object __1, ref bool __result) { Orders.Add(__1); __result = true; return false; }

    private static object Bare(Type t) { return FormatterServices.GetUninitializedObject(t); }
    private static void Put(object o, string field, object value) { AccessTools.Field(o.GetType(), field).SetValue(o, value); }

    private static T Window<T>() where T : class
    {
        object w = Bare(typeof(T));
        AccessTools.Property(typeof(T), "World").GetSetMethod(true).Invoke(w, new object[] { _guest });
        return (T)w;
    }

    /// <summary>After Screens(): both worlds are there and the guest knows the host's numbers.</summary>
    private static void AircraftClicks()
    {
        Type guest = Mod("AircraftGuest"), buttons = Mod("AircraftButtons"), link = Mod("AircraftLink"), item = Mod("AircraftItem"), kind = Mod("AircraftKind");
        object map = See("StateApplier", "Map");
        MethodInfo hostId = map.GetType().GetMethod("HostIdLive", Any);
        Entity[] known = Enumerable.Range(0, 400).Where(i => _guest.EntityManager.IsAlive(i)).Select(i => _guest.EntityManager.GetEntity(i))
            .Where(e => (int)hostId.Invoke(map, new object[] { e.ID }) >= 0).Take(4).ToArray();
        Check("the guest knows some of the host's things", known.Length == 4, known.Length.ToString());
        if (known.Length < 4) { return; }
        Entity first = known[0], twin = known[1], ufo = known[2], plane = known[3];

        Func<int, string, string, Entity, object> line = (key, what, name, e) =>
        {
            object i = Activator.CreateInstance(item);
            Put(i, "Key", key);
            Put(i, "Kind", Enum.Parse(kind, what));
            Put(i, "CanOrder", true);
            Put(i, "Name", name);
            Put(i, "Status", "");
            Put(i, "Id", hostId.Invoke(map, new object[] { e.ID }));
            return i;
        };
        object[] lines = { line(11, "Squadron", "Angel", first), line(12, "Squadron", "Angel", twin), line(13, "Ufo", "Scout", ufo), line(14, "Aircraft", "Angel-1", plane) };
        Array items = Array.CreateInstance(item, lines.Length);
        for (int i = 0; i < lines.Length; i++) { items.SetValue(lines[i], i); }
        object view = Activator.CreateInstance(Mod("AircraftViewMsg"), true);
        Put(view, "Items", items);
        Put(view, "Open", true);

        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any), runner = link.GetField("_runner", Any), pending = guest.GetField("_pending", Any);
        object off = mode.GetValue(null), active = Enum.Parse(mode.FieldType, "Active"), noRunner = runner.GetValue(null);
        MethodInfo setView = guest.GetProperty("View", Any).GetSetMethod(true);
        object fake = Bare(Mod("Runner"));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(fake, new IntPtr(1)); // else Unity calls it null
        fake.GetType().GetProperty("Transport", Any).GetSetMethod(true).Invoke(fake, new[] { Bare(Mod("NetTransport")) });

        var h = new Harmony("aircraft-check");
        h.Patch(AccessTools.Method(link, "Send"), new HarmonyMethod(typeof(PackCheck).GetMethod("TakeOrder", Any)));
        buttons.GetMethod("Apply", Any).Invoke(null, new object[] { h });
        Mod("GuestScreens").GetMethod("Apply", Any).Invoke(null, new object[] { h });
        Func<string> told = () => (string)See("GuestScreens", "Text") ?? "nothing";
        Func<string> sent = () => string.Join(" ", Orders.Select(o => Of(o, "Action") + ":" + string.Join(",", ((int[])Of(o, "Units")).Select(u => u.ToString()).ToArray()) + ">" + Of(o, "Target")).ToArray());
        Action answered = () => { pending.SetValue(null, null); Orders.Clear(); };
        Action<string, Entity> press = (button, e) => 
        {
            MethodInfo m = AccessTools.DeclaredMethod(typeof(AirSquadronInfoElement), button);
            m.Invoke(Window<AirSquadronInfoElement>(), m.GetParameters().Select(p => p.ParameterType == typeof(Entity) ? (object)e : null).ToArray());
        };
        try
        {
            mode.SetValue(null, active);
            press("OnReturnToBase", twin);
            Check("no connection: nothing is sent and the guest is told", Orders.Count == 0 && told().StartsWith("The map is not live"), sent() + "; told " + told());

            runner.SetValue(null, fake);
            press("OnReturnToBase", twin);
            Check("no list yet: the same", Orders.Count == 0 && told().Contains("F6"), sent() + "; told " + told());

            setView.Invoke(null, new[] { view });
            press("OnReturnToBase", twin);
            Check("return: the squadron that was clicked, not the other one of the same name", sent() == "Return:12>0", sent() + "; told " + told());
            press("OnPatrolLocalArea", first);
            Check("a second click before the answer is not lost without a word", Orders.Count == 1 && told() == "Wait for the last order", sent() + "; told " + told());
            answered();
            press("OnPatrolLocalArea", first);
            Check("patrol", sent() == "Patrol:11>0", sent() + "; told " + told());
            answered();
            press("OnReturnToBase", _guest.CreateEntity());
            Check("something the host does not list", Orders.Count == 0 && told().StartsWith("The host does not have that"), sent() + "; told " + told());

            // What the launch window calls when its button is pressed.
            var launch = (Action<IList<Entity>, Entity>)Delegate.CreateDelegate(typeof(Action<IList<Entity>, Entity>), buttons.GetMethod("Launch", Any));
            var can = (Func<IList<Entity>, Entity, Result>)Delegate.CreateDelegate(typeof(Func<IList<Entity>, Entity, Result>), buttons.GetMethod("CanLaunch", Any));
            launch(new[] { plane }, ufo);
            Check("launch", sent() == "Launch:14>13", sent() + "; told " + told());
            Result r = can(new[] { plane }, ufo);
            Check("the launch window says why it must wait", r.Failed && r.FormattedMessages.Contains("Wait for the last order"), r.Failed + " " + r.FormattedMessages);
            answered();
            launch(new[] { plane }, first);
            Check("a squadron is no target", Orders.Count == 0, sent());

            Put(view, "Open", false);
            press("OnReturnToBase", twin);
            Check("switched off by the host: nothing is sent, F6 is named", Orders.Count == 0 && told().StartsWith("The host does not allow") && told().Contains("F6"), sent() + "; told " + told());
            r = can(new[] { plane }, ufo);
            Check("nor from the launch window", r.Failed && r.FormattedMessages.Contains("F6"), r.Failed + " " + r.FormattedMessages);
            Put(view, "Open", true);

            press("OnEngage", twin);
            Check("an air battle stays with the host", Orders.Count == 0, sent());

            // Alone and on the host every one of these hooks lets the game's handler run.
            mode.SetValue(null, off);
            var stops = new List<string>();
            foreach (MethodInfo m in buttons.GetMethods(Any | BindingFlags.DeclaredOnly).Where(m => m.Name.EndsWith("Prefix")))
            {
                if (!(bool)m.Invoke(null, new object[m.GetParameters().Length])) { stops.Add(m.Name); }
            }
            Check("alone the game's own handlers run", stops.Count == 0 && Orders.Count == 0, string.Join(", ", stops.ToArray()) + " " + sent());
        }
        finally
        {
            mode.SetValue(null, off);
            runner.SetValue(null, noRunner);
            guest.GetMethod("Reset", Any).Invoke(null, null);
            h.UnpatchAll("aircraft-check");
        }
    }
}
