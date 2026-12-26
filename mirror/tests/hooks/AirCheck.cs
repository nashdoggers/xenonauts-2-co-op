// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Artitas;
using Common.Mechanics.Factions;
using HarmonyLib;
using UnityEngine;
using Xenonauts.AirCombat;
using Xenonauts.AirCombat.Core;
using Xenonauts.Strategy.Systems;
using Players = Xenonauts.XenonautsConstants.Players;

/// <summary>
/// The guest's radar picture of the host's air battle: the mod's own look at a small battle in the game's own world
/// for it, the bytes, and what the guest makes of them. The battle itself is set up here, nobody flies it.
/// </summary>
internal static partial class PackCheck
{
    private static World _map;

    private static bool MapWorld(ref World __result) { __result = _map; return false; }
    private static bool Broken() { throw new InvalidOperationException("test"); }

    private sealed class Sky
    {
        internal World World;
        internal Entity Ours, Theirs;
        internal object Driver;

        internal Sky(float x)
        {
            World = new GlobalWorldConfiguration().Build();
            World.RegisterSystem(new ACLogicSystem());
            World.Initialize(0);
            Entity alien = World.CreateEntity(), human = World.CreateEntity();
            alien.AddName(Players.ALIEN).JoinPlayers();
            human.AddName("test").JoinPlayers();
            Ours = Plane("Angel-1", human, x);
            Theirs = Plane("Scout", alien, x + 20f);
            Driver = FormatterServices.GetUninitializedObject(typeof(AirCombatController));
            AccessTools.Field(typeof(AirCombatController), "_acWorld").SetValue(Driver, World);
            Go(ACStates.Deploy, 0);
        }

        private Entity Plane(string name, Entity owner, float x)
        {
            Entity e = World.CreateEntity();
            e.AddName(name);
            e.AddTransformation(new Vector3(x, 0f, 5f), new Quaternion(0f, 0f, 0f, 1f));
            e.AddHitPoints(0f, 100f, 100f);
            e.LinkToOwner(owner);
            e.JoinAircraft();
            return e;
        }

        internal void Go(ACStates state, int speed)
        {
            var logic = World.GetSystem<ACLogicSystem>();
            AccessTools.PropertySetter(logic.StateMachine.GetType(), "State").Invoke(logic.StateMachine, new object[] { state });
            AccessTools.PropertySetter(typeof(ACLogicSystem), "Speed").Invoke(logic, new object[] { speed });
        }
    }

    private static void Air()
    {
        Type link = Mod("AirCombatLink");
        var h = new Harmony("air-check");
        Func<string, HarmonyMethod> mine = n => new HarmonyMethod(typeof(PackCheck).GetMethod(n, Any));
        h.Patch(AccessTools.PropertyGetter(Mod("ScreenGuard"), "StrategyWorld"), mine("MapWorld"));
        _map = new GlobalWorldConfiguration().Build();
        var system = new AirCombatDriverSystem();
        _map.RegisterSystem(system);
        _map.Initialize(0);
        FieldInfo driver = AccessTools.Field(typeof(AirCombatDriverSystem), "_acDriver"), peer = Mod("SessionHost").GetField("_guestPeerId", Any), talk = AccessTools.Field(_runner.GetType(), "_sessionId");
        float now = 100f;
        int statuses = 0, frames = 0;
        Do("AirCombatLink", "Reset");

        // One look of the host, over the wire, to the guest.
        Action tick = () =>
        {
            now += 0.2f;
            Wire.Clear();
            Do("AirCombatLink", "HostTick", _runner, now);
            statuses = frames = 0;
            foreach (byte[] bytes in Wire)
            {
                var a = new object[] { bytes, talk.GetValue(_runner), null };
                if (!(bool)Mod("MsgCodec").GetMethods(Any).First(m => m.Name == "TryDecode" && m.GetParameters().Length == 3).Invoke(null, a)) { throw new Exception("unreadable air message"); }
                bool frame = a[2].GetType().Name == "AirCombatFrameMsg";
                if (frame) { frames++; } else { statuses++; }
                Do("AirCombatLink", frame ? "OnFrame" : "OnStatus", a[2], now);
            }
        };
        Func<object> picture = () => Do("AirCombatLink", "GuestPicture", _runner);
        Func<int> count = () => (int)AccessTools.PropertyGetter(picture().GetType(), "Frames").Invoke(picture(), null);
        Func<string> text = () => (string)Do("AirCombatLink", "GuestText", _runner);
        Func<Entity, string> seen = e =>
        {
            object p = picture();
            if (p == null) { return "no picture"; }
            object u = AccessTools.Method(p.GetType(), "Find").Invoke(p, new object[] { e.ID });
            return u == null ? "not there" : Of(u, "Name") + (Of(u, "Alien").Equals(true) ? " theirs" : " ours") + " at " + Math.Round((float)Of(u, "X")) + " " + Of(u, "State");
        };
        Action<string, bool> want = (what, ok) => Check("air, " + what, ok, "status " + statuses + ", frames " + frames + ", text " + text() + ", picture " + (picture() != null) + "; " + string.Join(" | ", Said.Take(3).ToArray()));

        Said.Clear();
        tick();
        want("nothing is sent while nobody fights", Wire.Count == 0 && text() == null);
        var first = new Sky(100f);
        driver.SetValue(system, first.Driver);
        peer.SetValue(null, -1);
        tick();
        want("nothing is sent without a guest", Wire.Count == 0);
        peer.SetValue(null, 1);
        want("the box is ticked to begin with", (bool)See("AirCombatLink", "HostAllows"));
        tick();
        want("the guest is told and gets a picture", statuses == 1 && frames == 1 && text() != null && seen(first.Ours) == "Angel-1 ours at 100 Flying" && seen(first.Theirs) == "Scout theirs at 120 Flying");
        first.Go(ACStates.Combat, 2);
        first.Ours.AddTransformation(new Vector3(130f, 0f, 5f), new Quaternion(0f, 0f, 0f, 1f));
        first.Theirs.AddHitPoints(0f, 0f, 100f);
        tick();
        AccessTools.Method(picture().GetType(), "Step").Invoke(picture(), new object[] { now + 5f });
        want("an aircraft moves and one goes down: " + seen(first.Ours) + ", " + seen(first.Theirs), seen(first.Ours) == "Angel-1 ours at 130 Flying" && seen(first.Theirs) == "Scout theirs at 120 Destroyed");

        // The box, in the middle of the fight.
        Do("AirCombatLink", "Allow", false);
        tick();
        want("unticked: the picture goes, the text stays", statuses == 1 && frames == 0 && picture() == null && text() != null);
        tick();
        want("unticked: nothing more is sent", Wire.Count == 0);
        Do("AirCombatLink", "Allow", true);
        tick();
        want("ticked again: the picture is back", statuses == 1 && frames == 1 && seen(first.Ours) == "Angel-1 ours at 130 Flying");

        // The guest loads the campaign.
        FieldInfo freeze = Mod("MirrorState").GetField("HostJoinFreeze", Any);
        PropertyInfo freezes = Mod("MirrorState").GetProperty("HostJoinFreeze", Any);
        Action<bool> loading = on => { if (freeze != null) { freeze.SetValue(null, on); } else { freezes.SetValue(null, on, null); } };
        loading(true);
        try { tick(); } finally { loading(false); }
        want("no frames while the guest loads", frames == 0);

        // The fight is decided: the battle closes and the last picture stays until it has.
        tick();
        first.Go(ACStates.GameEnd, 0);
        first.Ours.Delete();
        tick();
        want("the last picture stays while the battle closes", Wire.Count == 0 && seen(first.Ours) == "Angel-1 ours at 130 Flying");
        var second = new Sky(900f); // before the guest heard that the first one is over
        driver.SetValue(system, second.Driver);
        tick();
        want("the next fight first takes the old picture down", statuses == 1 && frames == 0 && picture() == null);
        tick();
        want("the next fight has a picture of its own", frames == 1 && count() == 1 && seen(second.Ours) == "Angel-1 ours at 900 Flying");

        // The host restarted his game and the guest joined again: another session, and frames that count from one.
        for (int i = 0; i < 5; i++) { tick(); }
        talk.SetValue(_runner, Guid.NewGuid());
        want("another session shows nothing of the old one", picture() == null && text() == null);
        link.GetField("_number", Any).SetValue(null, 0);
        tick();
        want("joined again in a fight: the picture is there at once", statuses == 1 && frames == 1 && count() == 1);

        // What it costs the host.
        long best = long.MaxValue;
        // Short rounds, and more of them while the PC is busy with something else: the same limit, a fair clock.
        Stopwatch all = Stopwatch.StartNew();
        for (int n = 0; n < 25 || (best >= 1000 && all.ElapsedMilliseconds < 6000); n++)
        {
            Stopwatch s = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) { now += 0.2f; Do("AirCombatLink", "HostTick", _runner, now); }
            best = Math.Min(best, s.ElapsedTicks * 50000L / Stopwatch.Frequency); // of twenty looks, in microseconds each
        }
        Console.WriteLine("air, one look takes the host " + best + " microseconds");
        want("a look takes less than a millisecond, it took " + best + " microseconds", best < 1000);

        // A picture that fails is given up; the fight and the text go on.
        MethodInfo frameOf = link.GetMethod("Frame", Any);
        h.Patch(frameOf, mine("Broken"));
        Said.Clear();
        for (int i = 0; i < 8; i++) { tick(); }
        want("a picture that keeps failing goes, the text stays", picture() == null && text() != null && !(bool)Of2(link, "_failed"));
        h.Unpatch(frameOf, HarmonyPatchType.Prefix, "air-check");
        Do("AirCombatLink", "Allow", false);
        Do("AirCombatLink", "Allow", true);
        tick();
        want("the box starts it again", frames == 1 && picture() != null);

        driver.SetValue(system, null);
        tick(); tick(); tick(); tick();
        want("after the fight nothing is left on the guest's screen", text() == null && picture() == null);
        tick();
        want("and nothing more is sent", Wire.Count == 0);
        Do("AirCombatLink", "Reset");
        talk.SetValue(_runner, Talk);
        h.UnpatchAll("air-check");
    }

    private static object Of2(Type t, string name) { return t.GetField(name, Any).GetValue(null); }
}
