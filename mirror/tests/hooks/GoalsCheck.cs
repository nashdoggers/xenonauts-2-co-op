// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Artitas.Systems;
using Artitas.Utils;
using Common.UI.Toasts;
using HarmonyLib;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Systems.Objectives;
using Xenonauts.GroundCombat.UI;

/// <summary>
/// The mission goals and the notices of the host on the guest's battle screen: the game's own events in two worlds, the
/// mod's hooks, the bytes between them. Only the picture is a list here, as the game draws it with the engine.
/// </summary>
internal static partial class PackCheck
{
    /// <summary>In place of GCObjectivesFragment and ToastSystem.</summary>
    private sealed class BattleScreen : EventSystem
    {
        internal readonly GCObjectivesFragment Panel = (GCObjectivesFragment)Bare(typeof(GCObjectivesFragment));
        internal readonly List<string> Notices = new List<string>();
        internal string Goals = "";
        internal bool There = true;

        [Subscriber]
        public void Draw(ObjectiveUIUpdateCommand c)
        {
            if (!There) { return; }
            if ((bool)Do("BattleGoals", "DrawPrefix", Panel)) { Goals = string.Join("|", c.Statuses.Select(s => (int)s.Result + s.Text).ToArray()); }
            Do("BattleGoals", "DrawPostfix", Panel, c); // Harmony runs it either way
        }

        [Subscriber]
        public void Say(ShowToastCommand c) { Notices.Add(c.Message); }
    }

    private static string Start(BattleScreen s) { return s.Goals.Substring(0, Math.Min(120, s.Goals.Length)) + " notices " + string.Join("|", s.Notices.ToArray()); }

    private static ObjectiveUIUpdateCommand Goals(params string[] lines)
    {
        var c = new ObjectiveUIUpdateCommand();
        c.Statuses.AddRange(lines.Select(l => new ObjectiveUIUpdateCommand.ObjectiveStatus((Objective.Result)(l[0] - '0'), l.Substring(1))));
        return c;
    }

    private static void BattleTexts()
    {
        Type goals = Mod("BattleGoals");
        var host = new BattleScreen();
        var guest = new BattleScreen();
        _host = Build(host).World;
        _guest = Build(guest).World;
        foreach (World w in new[] { _host, _guest }) { w.Name = (string)See("BattleWatch", "WorldName"); }
        host.Panel.World = _host;
        guest.Panel.World = _guest;
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any), freeze = Mod("MirrorState").GetField("HostJoinFreeze", Any), seat = Mod("SessionHost").GetField("_guestPeerId", Any), open = Mod("BattleWatch").GetField("_open", Any);
        object off = mode.GetValue(null), nobody = seat.GetValue(null);
        Action<Action> onGuest = act => { mode.SetValue(null, Enum.Parse(mode.FieldType, "Active")); try { act(); } finally { mode.SetValue(null, off); } };
        // One frame of the host, then the guest reads the bytes and has a frame too.
        Func<int> frame = () =>
        {
            Wire.Clear();
            Do("BattleGoals", "Flush", _runner);
            onGuest(() =>
            {
                foreach (byte[] bytes in Wire)
                {
                    var a = new object[] { bytes, Talk, null };
                    if (!(bool)Mod("MsgCodec").GetMethods(Any).First(m => m.Name == "TryDecode" && m.GetParameters().Length == 3).Invoke(null, a)) { Said.Add("unreadable message"); continue; }
                    Do("BattleGoals", "OnGoals", a[2]);
                }
                goals.GetField("_next", Any).SetValue(null, 0f); // the clock stands still here
                Do("BattleGoals", "Tick");
            });
            return Wire.Count;
        };
        Action<string, bool> want = (what, ok) => Check("goals, " + what, ok, "host " + Start(host) + ", guest " + Start(guest) + ", sent " + Wire.Count + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));

        var h = new Harmony("goals-check");
        Said.Clear();
        h.Patch(AccessTools.PropertyGetter(Mod("BattleWatch"), "Live"), new HarmonyMethod(typeof(PackCheck).GetMethod("HostWorld", Any)));
        Do("BattleGoals", "Apply", h);
        try
        {
            // Goals drawn before anybody is there, then a guest gets its copy.
            seat.SetValue(null, -1);
            _host.HandleEvent(Goals("0Secure the area", "1Rescue <b>one</b> \\u003Cb>civilian", "2<size=<b>400%>Lost"));
            onGuest(() => _guest.HandleEvent(Goals("0Secure the area")));
            want("nothing is sent while the host is alone", frame() == 0 && guest.Goals == "0Secure the area");
            seat.SetValue(null, 7);
            want("nor before the guest has a copy of the battle", frame() == 0);
            freeze.SetValue(null, true);
            Do("BattleWatch", "NoteSerializing", _host);
            want("nor while it loads", (bool)open.GetValue(null) && frame() == 0);
            freeze.SetValue(null, false);
            guest.There = false;
            int first = frame(), second = frame();
            guest.There = true;
            onGuest(() => _guest.HandleEvent(Goals("0The guest's own")));
            want("a panel that is not there yet draws nothing old", first == 1 && second == 0 && guest.Goals == "0Secure the area");
            frame();
            want("the guest sees the host's goals, without tags", guest.Goals == "0Secure the area|1Rescue one /u003Cb>civilian|2size=400%>Lost");

            string now = guest.Goals;
            onGuest(() => _guest.HandleEvent(Goals("0The guest's own")));
            want("the guest's own count does not cover them", guest.Goals == now);
            _host.HandleEvent(Goals("0Secure the area", "1Rescue <b>one</b> \\u003Cb>civilian", "2<size=<b>400%>Lost"));
            want("the same goals are not sent twice", frame() == 0);
            _host.HandleEvent(Goals("0Return soldiers to dropship (1/8)"));
            _host.HandleEvent(Goals("0Return soldiers to dropship (2/8)"));
            want("only the newest goals go out", frame() == 1 && guest.Goals == "0Return soldiers to dropship (2/8)");
            Do("BattleWatch", "NoteSerializing", _host);
            want("a new copy is told again", frame() == 1);
            _host.HandleEvent(Goals(Enumerable.Range(0, 60).Select(i => "0" + new string('\u00e9', 4000)).ToArray()));
            want("far too many and too long goals are cut", frame() == 1 && guest.Goals.Split('|').Length == 32 && guest.Goals.Split('|').All(l => l.Length == 257));

            // ---- notices ----
            var hill = new KingOfTheHillGCObjective { Owner = _host.CreateEntity() };
            AccessTools.Method(hill.GetType(), "UpdateTurnsRemaining").Invoke(hill, new object[] { new KingOfHillTurnsEvent { RemainingTurns = 3 }, "Held by <color=red>us</color>" });
            Harmless(_host);
            want("a notice of the mission reaches the guest", frame() == 1 && guest.Notices.SequenceEqual(new[] { "Held by us" }));
            _host.HandleEvent(new ShowToastCommand("Not enough time units", 2f));
            want("one that answers the host's click does not", host.Notices.Count == 2 && frame() == 0 && guest.Notices.Count == 1);

            // Where the game writes the notices we send. A name that is gone after an update of the game would only make them stop.
            ConstructorInfo made = typeof(ShowToastCommand).GetConstructors().Single();
            Func<string, IEnumerable<MethodBase>> says = name => typeof(ShowToastCommand).Assembly.GetTypes().Where(t => t.FullName == name || t.FullName.StartsWith(name + "+", StringComparison.Ordinal))
                .SelectMany(t => t.GetMethods(Any | BindingFlags.DeclaredOnly)).Where(m => Makes(m, made)).Cast<MethodBase>();
            foreach (string name in (string[])See("BattleGoals", "NoteClasses"))
            {
                MethodBase[] from = says(name).Where(m => (bool)Do("BattleGoals", "Shares", name, m.Name)).ToArray();
                Check("goals, the game writes notices in " + name, from.Length > 0, "nowhere there");
            }
            // The game test (BattleGoalsScene) has the mission word its goals anew, by the name of the method: with nothing, or with the round.
            ConstructorInfo drawn = typeof(ObjectiveUIUpdateCommand).GetConstructors().Single();
            Type[] worded = typeof(Objective).Assembly.GetTypes().Where(t => typeof(Objective).IsAssignableFrom(t) && t.GetMethods(Any | BindingFlags.DeclaredOnly).Any(m => Makes(m, drawn))).ToArray();
            string[] deaf = worded.Where(t => new[] { new Type[0], new[] { typeof(int) } }.All(p => t.GetMethod("UpdateObjectiveText", Any, null, p, null) == null)).Select(t => t.Name).ToArray();
            Check("goals, the game test can have every mission word them anew", worded.Length > 0 && deaf.Length == 0, worded.Length + " classes, not: " + string.Join(", ", deaf));
            string wound = (string)See("BattleGoals", "NewWound");
            Check("goals, a new wound is told by each game itself", says("Xenonauts.GroundCombat.BleedingSystem").Any(m => m.Name == wound) && !(bool)Do("BattleGoals", "Shares", "Xenonauts.GroundCombat.BleedingSystem", wound), "sent");
            foreach (string own in new[] { "Xenonauts.GroundCombat.StunSystem", "Xenonauts.GroundCombat.Animation.Acts.CrouchAct", "Xenonauts.GroundCombat.UI.GCTurnControlFragment", "X2Coop.Battle.BattleOrders" })
            {
                Check("goals, a notice stays where it is: " + own, !(bool)Do("BattleGoals", "Shares", own, "Any"), "sent");
            }
            Check("goals, nothing went wrong on the way", Said.Count == 0 && (int)See("BattleGoals", "Failed") == 0, string.Join(" | ", Said.Take(3).ToArray()));

            // The battle ends: neither side may hold on to its world.
            _host.Dispose();
            _guest.Dispose();
            Do("BattleGoals", "Flush", _runner);
            Check("goals, a finished battle is let go", See("BattleGoals", "_from") == null && See("BattleGoals", "_for") == null, "still held");
        }
        finally
        {
            h.UnpatchAll("goals-check");
            open.SetValue(null, false);
            freeze.SetValue(null, false);
            seat.SetValue(null, nobody);
        }
    }

    /// <summary>Lets the world hand out what is queued.</summary>
    private static void Harmless(World w) { w.Process(); }

    private static bool Makes(MethodBase m, ConstructorInfo what)
    {
        MethodBody body = m.GetMethodBody();
        byte[] il = body == null || m.Module != what.Module ? new byte[0] : body.GetILAsByteArray();
        for (int i = 0; i + 4 < il.Length; i++) { if (il[i] == 0x73 && BitConverter.ToInt32(il, i + 1) == what.MetadataToken) { return true; } } // newobj
        return false;
    }
}
