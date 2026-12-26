// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Artitas;
using Artitas.Core.Utils;
using Artitas.Systems;
using HarmonyLib;
using Strategy.Data.EntityEffects;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.EntityEffects;
using Xenonauts.Strategy.Data.Prerequisites;

/// <summary>
/// The campaign's timeline from the host's world to the guest's: whole once, then only the flags of the waves that have
/// come, and whole again whenever the flags would not do. After each step both must hold the same, word for word.
/// </summary>
internal static partial class PackCheck
{
    private static readonly Dictionary<string, int> Settings = new Dictionary<string, int>();

    private static bool Setting(string __0, ref int __result) { int v; if (!Settings.TryGetValue(__0, out v)) { return true; } __result = v; return false; }

    /// <summary>As in timeline_invasion.json: each wave brings a template of its own with a timeline in it.</summary>
    private static PrerequisiteClockStepEffect Wave(int n)
    {
        var small = new Template();
        small.AddName("Wave " + n);
        small.AddTimeline(new List<IEntityEffect> { new PrerequisiteClockStepEffect { Active = true, ClockStep = ClockStep.Tock(), Prerequisite = new SuccessPrerequisite(), SuccessEffects = new List<IEntityEffect>(), FailureEffects = new List<IEntityEffect>() } });
        return new PrerequisiteClockStepEffect
        {
            Active = true,
            ClockStep = ClockStep.Tock(),
            Prerequisite = new GeoscapeDateTimeRangePrerequisite { Min = new DateTime(2020, 1, 1).AddDays(n), Max = new DateTime(2020, 1, 2).AddDays(n), InclusiveMin = true, Randomize = true },
            SuccessEffects = new List<IEntityEffect> { new CreateTemplateEffect { TemplateRef = new Reference<Template>(small), CopyComponentTypes = new List<Type>() } },
        };
    }

    private static List<IEntityEffect> Waves(int n) { return Enumerable.Range(0, n).Select(i => (IEntityEffect)Wave(i)).ToList(); }

    /// <summary>In Sync(), with its two worlds. <paramref name="carry"/>: one frame of the host, sent and applied.</summary>
    private static void Timelines(World host, World guest, Action carry)
    {
        SlotNames(typeof(ClockStep));
        var h = new Harmony("timeline-check");
        h.Patch(AccessTools.Method(Mod("DebugSettings"), "GetInt"), new HarmonyMethod(typeof(PackCheck).GetMethod("Setting", Any)));
        Settings["inPlaceMs"] = 1; // look for changes at each frame, not once a second
        Settings["deltaHeavyMs"] = 50; // and send a large value again without the usual second between
        try
        {
            MethodInfo canon = Mod("WorldHash").GetMethod("Canon", Any), local = Mod("EntityIdMap").GetMethod("GuestIdLive", Any);
            object map = Mod("StateApplier").GetProperty("Map", Any).GetValue(null, null);
            Func<World, Entity, string> text = (w, e) =>
            {
                var sb = new StringBuilder();
                return e != null && e.HasTimeline() && (bool)canon.Invoke(null, new object[] { typeof(TimelineComponent), e.Timeline(), w.GetSystem<ArtitasSerializationSystem>().Serializer, sb }) ? sb.ToString() : "none";
            };
            Entity mine = host.CreateEntity(), few = host.CreateEntity();
            mine.AddTimeline(Waves(202));
            few.AddTimeline(Waves(3));
            Func<Entity, Entity> twin = e => { int id = (int)local.Invoke(map, new object[] { e.ID }); return id < 0 ? null : guest.EntityManager.GetEntity(id); };
            Func<string> ways = () => string.Join(" ", Sent.Where(o => ((string)Of(o, "ComponentType") ?? string.Empty).EndsWith("TimelineComponent")).Select(o => Of(o, "Kind") + "/" + ((byte[])Of(o, "Payload")).Length).ToArray());
            Action<string, Entity, string> then = (what, e, way) =>
            {
                Said.Clear();
                System.Threading.Thread.Sleep(3);
                carry();
                string sent = ways(), a = text(host, e), b = text(guest, twin(e));
                Check(what + ": goes as " + way, sent.StartsWith(way) && !sent.Contains(" "), sent + "; " + string.Join(" | ", Said.Take(3).ToArray()));
                Check(what + ": both have the same", a == b && a != "none", a.Length + " and " + b.Length + " letters");
            };
            Func<Entity, int, PrerequisiteClockStepEffect> step = (e, i) => (PrerequisiteClockStepEffect)e.Timeline().value[i];

            Said.Clear();
            carry();
            Check("a new timeline: goes whole", ways().Split(' ').All(s => s.StartsWith("SetComponent")) && ways().Contains(" "), ways());
            Check("a new timeline: both have the same", text(host, mine) == text(guest, twin(mine)) && text(host, few) == text(guest, twin(few)) && text(host, mine).Length > 10000, text(host, mine).Length + " letters");
            carry();
            Check("nothing happens: nothing is sent", Sent.Count == 0, ways());

            object had = twin(mine).Timeline();
            step(mine, 0).Active = false;
            then("the first wave has come", mine, "TimelineFlags/37");
            Check("the guest keeps its list, and the rest of its game with it", ReferenceEquals(had, twin(mine).Timeline()) && !step(twin(mine), 0).Active && step(twin(mine), 1).Active, "another one");
            step(mine, 1).Active = step(mine, 7).Active = step(mine, 201).Active = false;
            then("three at once", mine, "TimelineFlags/37");
            step(mine, 7).Active = true;
            then("one is on again", mine, "TimelineFlags/37");

            step(few, 1).Active = false;
            then("a short timeline", few, "SetComponent");
            mine.Timeline().value.Add(Wave(202));
            then("a wave more", mine, "SetComponent");
            step(mine, 8).Active = false;
            then("flags again after that", mine, "TimelineFlags/37");
            mine.AddTimeline(Waves(120));
            step(mine, 3).Active = false;
            then("another timeline in its place", mine, "SetComponent");

            // The guest has another list, whatever the reason: nothing of the flags is taken, and the world check's repair makes it right.
            twin(mine).Timeline().value.RemoveAt(5);
            step(mine, 9).Active = false;
            Said.Clear();
            System.Threading.Thread.Sleep(3);
            carry();
            Check("flags for another list are refused, with a line in the log", ways().StartsWith("TimelineFlags") && step(twin(mine), 8).Active && Said.Any(s => s.Contains("do not fit")), ways() + "; " + string.Join(" | ", Said.ToArray()));
            int cid = host.ComponentManager.FindComponentId(typeof(TimelineComponent));
            Mod("ReplicationSource").GetMethod("Requeue", Any).Invoke(null, new object[] { host, mine.ID, cid });
            step(mine, 10).Active = false;
            then("sent again by the world check", mine, "SetComponent");

            // A copy of the campaign was cut: what the guest loads is what the host has now, and the next change goes as flags.
            Mod("ReplicationSource").GetMethod("OnSaveSerialized", Any).Invoke(null, null);
            System.Threading.Thread.Sleep(3);
            carry();
            Check("after a full copy: nothing is sent by itself", ways().Length == 0, ways());
            step(mine, 11).Active = false;
            then("after a full copy", mine, "TimelineFlags/26");

            // The number of a thing that is gone goes to a new one, with a list just like the old one.
            int old = mine.ID;
            mine.Delete();
            Entity next = null;
            for (int i = 0; i < 100 && (next == null || next.ID != old); i++) { next = host.CreateEntity(); }
            next.AddTimeline(Waves(120));
            if (next.ID == old) { then("a new thing with an old number", next, "SetComponent"); }
            else { Check("a new thing with an old number", false, "the number was not used again"); }

            Settings["timelineFlags"] = 0;
            step(next, 0).Active = false;
            then("switched off", next, "SetComponent");
        }
        finally { Settings.Clear(); h.UnpatchAll("timeline-check"); }
    }

    private static World _fightMap;
    private static bool FightMap(ref World __result) { __result = _fightMap; return false; }

    /// <summary>In Sync(): the list of fights of an aircraft goes over, and its radar's on/off mark is no difference.</summary>
    private static void Fights(World host, World guest, Action carry)
    {
        MethodInfo canon = Mod("WorldHash").GetMethod("Canon", Any), local = Mod("EntityIdMap").GetMethod("GuestIdLive", Any);
        object map = Mod("StateApplier").GetProperty("Map", Any).GetValue(null, null);
        Func<Entity, Entity> twin = e => { int id = (int)local.Invoke(map, new object[] { e.ID }); return id < 0 ? null : guest.EntityManager.GetEntity(id); };
        Entity plane = host.CreateEntity(), mission = host.CreateEntity();
        plane.AddName("Angel");
        plane.AddCombatantMissionHistory(new List<Guid>());
        mission.AddName("Fight");
        mission.LinkToMissionCombatants(plane);
        carry();
        Func<string> both = () => { Entity g = twin(plane); return plane.CombatantMissionHistory().Count + " and " + (g != null && g.HasCombatantMissionHistory() ? g.CombatantMissionHistory().Count : -1); };
        Check("a plane without a fight: both have the same", both() == "0 and 0", both());
        plane.CombatantMissionHistory().Add(Guid.NewGuid());
        carry();
        string alone = both();
        var h = new Harmony("fight-check");
        _fightMap = host;
        h.Patch(AccessTools.PropertyGetter(Mod("ScreenGuard"), "StrategyWorld"), new HarmonyMethod(typeof(PackCheck).GetMethod("FightMap", Any)));
        try
        {
            Do("InPlaceMarks", "FightPostfix", mission);
            carry();
        }
        finally { h.UnpatchAll("fight-check"); _fightMap = null; }
        Check("a fight is written into the list the guest has too", alone == "1 and 0" && both() == "1 and 1", alone + ", then " + both());

        Func<float, bool, string> radar = (range, on) =>
        {
            var c = new Xenonauts.Strategy.Components.Radar.DetectionStrategyComponent();
            c.value = new Xenonauts.Strategy.Components.Radar.ProximityDetectionStrategy { DetectionRange = range, IsActive = on };
            var sb = new StringBuilder();
            return (bool)canon.Invoke(null, new object[] { c.GetType(), c, host.GetSystem<ArtitasSerializationSystem>().Serializer, sb }) ? sb.ToString() : "none";
        };
        Check("a radar switched off is no difference, another range is", radar(48f, true) == radar(48f, false) && radar(48f, true) != radar(40f, true) && radar(48f, true).Contains("DetectionRange"), radar(48f, true) + " / " + radar(48f, false));
    }
}
