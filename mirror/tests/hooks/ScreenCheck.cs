// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Artitas;
using Artitas.Components;
using Artitas.Systems;
using HarmonyLib;
using Xenonauts.Common.Stats;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.UI;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.UI.Components.Project;
using Xenonauts.Strategy.UI.Elements.Project.Engineering;

/// <summary>Stands for a campaign screen: hears of a change and redraws by a task, as the soldier list does.</summary>
namespace StandIn.Strategy.UI
{
    internal static class Screen
    {
        internal static int Drawn;
        internal static void Watch(Entity e) { e.RegisterComponentUpdate<TimeUnits>((x, was, now) => x.AddTask(y => Drawn++), false); }
        internal static void Break(Entity e) { e.RegisterComponentUpdate<TimeUnits>((x, was, now) => x.AddTask(y => { throw new InvalidOperationException("a screen that fails"); }), false); }
    }
}

/// <summary>What the guest's own screens may and may not do, with the hooks as the mod attaches them.</summary>
internal static partial class PackCheck
{
    /// <summary>The mod's answer for a task that runs this method of the game.</summary>
    private static bool Draws(string type, string method)
    {
        Type t = AccessTools.TypeByName(type);
        MethodInfo ask = Mod("MirrorFirewall").GetMethod("ScreenTask", Any), run = t == null ? null : AccessTools.DeclaredMethod(t, method);
        if (run == null) { throw new MissingMethodException(type, method); }
        var task = new TaskComponent();
        task.Initialize((Action<Entity>)Delegate.CreateDelegate(typeof(Action<Entity>), FormatterServices.GetUninitializedObject(t), run));
        return ask != null && (bool)ask.Invoke(null, new object[] { task });
    }

    private static void Screens()
    {
        foreach (string s in new[] { "StateApplier", "DeltaSink", "ReplicationSource" }) { Do(s, "Reset"); }
        Do("DeltaSender", "Reset", "screen check");
        Side host = Build(new DelayedTaskSystem()), guest = Build(new DelayedTaskSystem());
        _host = host.World;
        _guest = guest.World;
        Known.Clear();
        Carry();
        Known.Clear();
        Differ(); // what differs from the start is not the question here
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any);
        object off = mode.GetValue(null), active = Enum.Parse(mode.FieldType, "Active");
        FieldInfo link = Mod("SessionClient").GetField("_state", Any);
        object idle = link.GetValue(null), joined = Enum.Parse(link.FieldType, "InSession");
        Action<Action> asLost = act => { mode.SetValue(null, active); try { act(); } finally { mode.SetValue(null, off); } };
        Action<Action> asGuest = act => { link.SetValue(null, joined); try { asLost(act); } finally { link.SetValue(null, idle); } };

        // The host changes something, the guest's open screen redraws; other tasks stay refused.
        int other = 0;
        StandIn.Strategy.UI.Screen.Watch(guest.Soldier);
        guest.Soldier.RegisterComponentUpdate<TimeUnits>((x, was, now) => { if (other >= 0) { x.AddTask(y => other++); } }, false);
        Said.Clear();
        host.Soldier.AddTimeUnits(0f, 33f, 60f);
        Carry();
        string d = Differ();
        Check("a screen of the guest redraws after a change of the host", StandIn.Strategy.UI.Screen.Drawn == 1, "drawn " + StandIn.Strategy.UI.Screen.Drawn + "; " + string.Join(" | ", Said.Take(3).ToArray()));
        Check("no other task runs on the guest", other == 0, "ran " + other);
        Check("the screen's task is gone and both worlds are the same", !guest.Soldier.Has<TaskComponent>() && d == "", "left: " + guest.Soldier.Has<TaskComponent>() + "; " + d);
        asGuest(() => { guest.Kit.AddTask(y => other++); });
        Check("nor when the guest starts it", other == 0 && !guest.Kit.Has<TaskComponent>(), "ran " + other);
        other = -1;

        Said.Clear();
        guest.Kit.AddTimeUnits(0f, 1f, 1f);
        host.Kit.AddTimeUnits(0f, 1f, 1f);
        StandIn.Strategy.UI.Screen.Break(guest.Kit);
        host.Kit.AddTimeUnits(0f, 2f, 2f);
        Carry();
        d = Differ();
        Check("a screen that fails while it redraws makes no difference between the worlds", d == "" && guest.Kit.TimeUnits().Value == 2f, "has " + guest.Kit.TimeUnits().Value + "; " + d);

        // The game's own tasks: which of them only draw a campaign screen.
        foreach (string[] t in new[]
        {
            new[] { "Strategy.UI.Elements.Soldiers.SoldiersManageElement+<>c__DisplayClass41_0", "<CreateFamilies>b__7" },
            new[] { "Strategy.UI.Elements.Soldiers.SoldiersManageElement+<>c__DisplayClass41_0", "<CreateFamilies>b__8" },
            new[] { "Xenonauts.Strategy.UI.ArmoryElement+<>c__DisplayClass77_1", "<CreateFamilies>b__10" },
            new[] { "Xenonauts.Strategy.UI.ArmoryElement", "<CreateFamilies>b__77_12" },
        }) { Check("may run on the guest: " + t[0] + " " + t[1], Draws(t[0], t[1]), "refused"); }
        foreach (string[] t in new[]
        {
            new[] { "Xenonauts.GroundCombat.SightSystem+<>c__DisplayClass50_0", "<UpdateShroudBasedOnFOVAndFOL>b__0" },
            new[] { "Xenonauts.GroundCombat.UI.GCControlledActorController+<>c", "<ToggleChangedValue>b__95_1" },
            new[] { "Xenonauts.Strategy.Systems.ProjectSystem+<>c__DisplayClass43_0", "<CreateClaimedItems>b__0" },
        }) { Check("may not run on the guest: " + t[0] + " " + t[1], !Draws(t[0], t[1]), "let through"); }

        var h = new Harmony("screen-check");
        Said.Clear();
        Mod("GuestScreens").GetMethod("Apply", Any).Invoke(null, new object[] { h });
        Mod("BattleClicks").GetMethod("Apply", Any).Invoke(null, new object[] { h });
        try
        {
            // Dragging a soldier to another seat is refused before it starts.
            foreach (string[] s in new[]
            {
                new[] { "Xenonauts.Strategy.UI.Components.AircraftInfoController+<>c", "<OnCreate>b__73_9" },
                new[] { "Xenonauts.Strategy.UI.ArmoryElement+<>c", "<OnCreate>b__72_11" },
            })
            {
                Type t = AccessTools.TypeByName(s[0]);
                MethodInfo may = AccessTools.DeclaredMethod(t, s[1]);
                object screen = FormatterServices.GetUninitializedObject(t);
                bool alone = (bool)may.Invoke(screen, new object[] { null }), withHost = true;
                asGuest(() => withHost = (bool)may.Invoke(screen, new object[] { null }));
                Check("seats are dragged alone, not on the guest: " + s[0], alone && !withHost, "alone " + alone + ", guest " + withHost);
            }

            // Nor a row of the engineering queue. Without a campaign the screen itself fails right after the hook.
            var queue = (EngineeringQueueElement)FormatterServices.GetUninitializedObject(typeof(EngineeringQueueElement));
            Type rows = typeof(EngineeringQueueElement).Assembly.GetTypes().First(t => !t.IsAbstract && typeof(ProjectQueueController<EngineeringPoints>).IsAssignableFrom(t));
            queue.projectQueueController = (ProjectQueueController<EngineeringPoints>)FormatterServices.GetUninitializedObject(rows);
            queue.projectQueueController.allowDragAndDropReOrder = true;
            Action enter = () => { try { queue.OnEnter(null); } catch (NullReferenceException) { } };
            asGuest(enter);
            bool guestDrags = queue.projectQueueController.allowDragAndDropReOrder;
            enter();
            Check("queue rows are dragged alone, not on the guest", !guestDrags && queue.projectQueueController.allowDragAndDropReOrder, "guest " + guestDrags + ", alone " + queue.projectQueueController.allowDragAndDropReOrder);

            // A click on a dead soldier's portrait: the light must go back to the selected one.
            var portrait = (GCControlledActorController)FormatterServices.GetUninitializedObject(typeof(GCControlledActorController));
            MethodInfo click = AccessTools.DeclaredMethod(typeof(GCControlledActorController), "ToggleChangedValue");
            FieldInfo on = Mod("BattleClicks").GetField("_on", Any), again = Mod("BattleClicks").GetField("_again", Any);
            AccessTools.Field(typeof(GCControlledActorController), "_target").SetValue(portrait, guest.Soldier);
            var light = new List<string>();
            foreach (bool commands in new[] { true, false })
            {
                foreach (LifeStatusComponent.Status life in new[] { LifeStatusComponent.Status.Dead, LifeStatusComponent.Status.Conscious })
                {
                    guest.Soldier.AddLifeStatus(life);
                    foreach (bool lit in new[] { true, false })
                    {
                        on.SetValue(null, commands);
                        again.SetValue(null, false);
                        click.Invoke(portrait, new object[] { lit });
                        if ((bool)again.GetValue(null)) { light.Add((commands ? "guest " : "alone ") + life + (lit ? " lit" : " out")); }
                    }
                }
            }
            on.SetValue(null, false);
            again.SetValue(null, false);
            Check("only a dead soldier's portrait gives the light back", string.Join(", ", light.ToArray()) == "guest Dead lit", "after: " + string.Join(", ", light.ToArray()));
            Projects(h, asGuest, asLost, host, guest);
        }
        finally { h.UnpatchAll("screen-check"); }
    }

    /// <summary>The game's own project buttons: alone they do what they always did, on the guest each sends the order for what was clicked.</summary>
    private static void Projects(Harmony h, Action<Action> asGuest, Action<Action> asLost, Side host, Side guest)
    {
        Mod("ProjectClicks").GetMethod("Apply", Any).Invoke(null, new object[] { h });
        Mod("EngineeringLink").GetField("_runner", Any).SetValue(null, _runner);
        guest.World.CreateEntity().AddExcludeFromSerialization(); // from here on the two number differently
        Entity[] on = new[] { "queue", "first", "second", "project" }.Select(n => Clip(host, n, 1f)).ToArray(), here;
        Carry();
        here = on.Select(Twin).ToArray();
        Check("the guest numbers them differently", here.All(e => e != null) && !here.Select(e => e.ID).SequenceEqual(on.Select(e => e.ID)), "same numbers");

        int game = 0;
        Type rows = typeof(ProjectQueueRowController), about = typeof(ProjectInfoController);
        var row = (ProjectQueueRowController)FormatterServices.GetUninitializedObject(rows);
        var info = (ProjectInfoController)FormatterServices.GetUninitializedObject(about);
        row.moveUpListener = row.moveDownListener = row.dequeueListener = (q, t) => game++;
        row.deltaQuantityListener = (q, t, n) => game++;
        info.enqueueListener = (q, p) => game++;
        Action<object, Entity> show = (c, e) => AccessTools.PropertySetter(AccessTools.Property(c.GetType(), "Target").DeclaringType, "Target").Invoke(c, new object[] { new System.TTuple<Entity, Entity>(here[0], e) });
        show(info, here[3]);

        // What a press did: the game's own work, an order on its way to the host, or a word for the player.
        Func<string> hint = () => (string)Mod("GuestScreens").GetField("_hint", Any).GetValue(null);
        Func<string> did = () =>
        {
            if (Wire.Count == 0) { return game > 0 ? "game" : hint() ?? "nothing"; }
            var a = new object[] { Wire.Last(), Talk, null };
            Mod("MsgCodec").GetMethods(Any).First(m => m.Name == "TryDecode" && m.GetParameters().Length == 3).Invoke(null, a);
            return (game > 0 ? "game and " : "") + Of(a[2], "Action") + " " + Of(a[2], "Target") + " x" + Of(a[2], "Units") + (Wire.Count > 1 ? " and more" : "");
        };
        Func<object, string, object[], string> press = (c, name, args) =>
        {
            Wire.Clear();
            game = 0;
            MethodInfo m = AccessTools.DeclaredMethod(c.GetType(), name);
            m.Invoke(c, args ?? new object[m.GetParameters().Length]);
            return did();
        };
        Func<string> each = () =>
        {
            show(row, here[2]);
            return string.Join(", ", new[] { press(row, "OnProjectTaskMoveUp", null), press(row, "OnProjectTaskMoveDown", null), press(row, "OnProjectDequeue", null),
                press(row, "OnDeltaQuantity", new object[] { 10 }), press(info, "OnProjectEnqueue", null) });
        };
        Check("alone, the project buttons are the game's", each() == "game, game, game, game, game", each());
        string saw = null;
        asLost(() => saw = each());
        Check("while the connection is lost they say that", !saw.Contains("game") && !saw.Contains(" x") && !saw.Contains("allow it in F6") && saw.Contains("No connection to the host"), saw);
        asGuest(() => saw = each());
        Check("without the host's list the guest's project buttons only say so", !saw.Contains("game") && !saw.Contains(" x") && System.Text.RegularExpressions.Regex.Matches(saw, "allow it in F6").Count == 4, saw);

        // The host's list: keys 1 and 2 are the queue, 7 the project.
        Func<string, object[], object> make = (type, with) =>
        {
            object o = Activator.CreateInstance(Mod(type));
            for (int i = 0; i < with.Length; i += 2) { FieldInfo f = o.GetType().GetField((string)with[i], Any); f.SetValue(o, f.FieldType.IsEnum ? Enum.Parse(f.FieldType, (string)with[i + 1]) : with[i + 1]); }
            return o;
        };
        Func<string, object[], Array> list = (type, of) => { Array r = Array.CreateInstance(Mod(type), of.Length); of.CopyTo(r, 0); return r; };
        Guid epoch = Guid.NewGuid();
        long used = 0;
        Action offer = () => Do("EngineeringLink", "OnView", make("EngineeringViewMsg", new object[]
        {
            "SessionId", Talk, "Allowed", true, "Epoch", epoch, "LastSequence", used,
            "Items", list("EngineeringItem", new[] { make("EngineeringItem", new object[] { "Key", 7, "Id", on[3].ID }) }),
            "Bases", list("EngineeringBase", new[] { make("EngineeringBase", new object[]
            {
                "Key", 20, "QueueId", on[0].ID, "Staffed", true, "Can", new byte[1],
                "Queue", list("EngineeringTask", new[] { make("EngineeringTask", new object[] { "Key", 1, "Id", on[1].ID }), make("EngineeringTask", new object[] { "Key", 2, "Id", on[2].ID }) }),
            }) }),
        }));
        bool pause = true; // whether time goes by between two orders
        float clock = 1f;
        Action later = () => { clock += 1f; Do("ProjectClicks", "Tick", Talk, clock); };
        Func<string, string> answer = result =>
        {
            Wire.Clear();
            game = 0;
            used++;
            Do("EngineeringLink", "OnReceipt", make("EngineeringReceiptMsg", new object[] { "Epoch", epoch, "Sequence", used, "Result", result, "Units", 3, "Spent", 0, "Detail", "no alloys" }));
            offer();
            if (pause) { clock += 1f; }
            Do("ProjectClicks", "Tick", Talk, clock);
            string so = did();
            if (pause) { later(); }
            return so;
        };
        var got = new List<string>();
        asGuest(() =>
        {
            offer();
            show(row, here[2]);
            got.Add(press(row, "OnProjectTaskMoveUp", null)); got.Add(answer("Applied"));
            got.Add(press(row, "OnProjectTaskMoveDown", null));
            show(row, here[1]);
            got.Add(press(row, "OnProjectTaskMoveDown", null)); got.Add(answer("Applied"));
            got.Add(press(row, "OnDeltaQuantity", new object[] { 10 }));
            press(row, "OnDeltaQuantity", new object[] { 1 });
            got.Add(press(row, "OnDeltaQuantity", new object[] { 1 }));
            got.Add(press(info, "OnProjectEnqueue", null));
            got.Add(answer("Applied")); got.Add(answer("Refused"));
            got.Add(press(row, "OnDeltaQuantity", new object[] { -1 }));
            got.Add(press(info, "OnProjectEnqueue", null));
        });
        string all = string.Join(" | ", got.ToArray());
        var held = new List<string>();
        asGuest(() => // a plus button held down: the clicks of the first half second go together in the next order
        {
            answer("Applied");
            show(row, here[1]);
            pause = false;
            held.Add(press(row, "OnDeltaQuantity", new object[] { 1 }));
            answer("Refused");
            held.Add(press(row, "OnDeltaQuantity", new object[] { 1 }));
            held.Add(press(row, "OnDeltaQuantity", new object[] { 1 }));
            Wire.Clear();
            Do("ProjectClicks", "Tick", Talk, clock);
            held.Add(Wire.Count + " sent");
            later();
            held.Add(did());
            pause = true;
            answer("Applied");
        });
        Check("a held plus button sends its clicks together, half a second apart", string.Join(" | ", held.ToArray()) == "More 1 x1 | Asking the host... | Asking the host... | 0 sent | More 1 x2", string.Join(" | ", held.ToArray()));
        const string cancel = "Only the host can cancel a project or lower its number";
        Check("on the guest each project button sends its order", all == string.Join(" | ", new[]
        {
            "MoveUp 2 x1", "Moved up.", "That is already last.", "MoveUp 2 x1", "Moved down.", "More 1 x10", "Asking the host...", "Wait for the last order",
            "More 1 x2", "Not possible: no alloys", cancel, "Add 7 x1",
        }), all + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));
        Do("EngineeringLink", "Reset");
    }
}
