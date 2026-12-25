// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.FSM.Events;
using HarmonyLib;
using Xenonauts.Strategy.Systems;

/// <summary>Moments of an evening for two that went wrong when the code was read through, each with the mod's own code.</summary>
internal static partial class PackCheck
{
    private static readonly List<object> Told = new List<object>();

    private static bool TakeTold(object __0, ref bool __result) { Told.Add(__0); __result = true; return false; }

    /// <summary>After Screens(): both worlds are there.</summary>
    private static void Scenarios()
    {
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any);
        object off = mode.GetValue(null);
        Action<string, Action> with = (m, act) => { mode.SetValue(null, Enum.Parse(mode.FieldType, m)); try { act(); } finally { mode.SetValue(null, off); } };
        var h = new Harmony("scenario-check");

        // The host looks for aircraft targets once a second, all evening.
        Action ask = () => _host.FindOrRegisterFamily("scenario", () => new Family(Matcher.All<Common.Components.NameComponent>()));
        object manager = AccessTools.GetDeclaredFields(typeof(World)).Select(f => f.GetValue(_host)).First(v => v != null && v.GetType().Name == "FamilyManager");
        Func<int> count = () => ((IDictionary)Of(manager, "_families")).Count;
        ask();
        int one = count();
        for (int i = 0; i < 50; i++) { ask(); }
        Check("asking again for the list of targets adds nothing to the game", count() == one, one + " -> " + count());

        // The friend joins while the host is in a mission, and is told to wait at the main menu.
        FieldInfo state = Mod("SessionClient").GetField("_state", Any);
        object idle = state.GetValue(null);
        MethodInfo load = Mod("SaveSuppress").GetMethod("LoadGameCommandPrefix", Any), fresh = Mod("SaveSuppress").GetMethod("NewGameStartPrefix", Any);
        Func<bool> may = () => (bool)load.Invoke(null, new object[] { null }) || (bool)fresh.Invoke(null, null);
        Check("a player alone may open a campaign", may(), "refused");
        state.SetValue(null, Enum.Parse(state.FieldType, "InSession"));
        try { Check("a friend waiting for the host's game cannot open another", !may(), "let through"); }
        finally { state.SetValue(null, idle); }

        // The campaign ends in a battle: the host's game goes to the main menu while the friend still reads the ending.
        FieldInfo over = Mod("PopupLink").GetField("_over", Any);
        object end = Activator.CreateInstance(over.FieldType, true);
        AccessTools.Field(over.FieldType, "Won").SetValue(end, true);
        MethodInfo reason = Mod("GuestExit").GetMethod("NoteReason", Any);
        Func<string, string> why = r => { reason.Invoke(null, new[] { Enum.Parse(Mod("ExitReason"), r) }); return (string)See("GuestExit", "Text"); };
        over.SetValue(null, end);
        string won = why("HostEnded");
        int hold = (int)See("GuestExit", "HoldMs");
        over.SetValue(null, null);
        string plain = why("HostEnded");
        Check("the friend reads how the campaign ended", won.Contains("won") && hold >= 30000 && !plain.Contains("won") && (int)See("GuestExit", "HoldMs") < 10000, won + " / " + hold + " / " + plain);

        // Aliens reach a base: a window for the host, a line for the friend.
        h.Patch(AccessTools.PropertyGetter(Mod("ScreenGuard"), "StrategyWorld"), new HarmonyMethod(typeof(PackCheck).GetMethod("HostWorld", Any)));
        h.Patch(AccessTools.PropertyGetter(Mod("PopupLink"), "GuestThere"), new HarmonyMethod(typeof(PackCheck).GetMethod("Yes", Any)));
        h.Patch(Mod("PopupLink").GetMethods(Any).First(m => m.Name == "Send" && typeof(object).IsAssignableFrom(m.GetParameters()[0].ParameterType)
            && m.GetParameters()[0].ParameterType.Name == "NetMessage"), new HarmonyMethod(typeof(PackCheck).GetMethod("TakeTold", Any)));
        try
        {
            Told.Clear();
            var command = new TriggerCommand<StrategyUITriggers, object, StrategyUIStates>(StrategyUITriggers.ShowModal, new object(), StrategyUIStates.GeoBaseDefence);
            Mod("PopupLink").GetMethod("HostSaw", Any).Invoke(null, new object[] { command });
            Check("the friend hears of aliens at a base", Told.Count == 1 && ((string)Of(Told[0], "Title")).Contains("base"), Told.Count + " messages");
        }
        finally { h.UnpatchAll("scenario-check"); }

        // The tutorial's script, which cannot run on a copy, must not lock the friend's mouse and keys.
        Mod("GuestScreens").GetMethod("Apply", Any).Invoke(null, new object[] { h });
        try
        {
            var battle = (BaseSystem)Bare(typeof(GroundCombat.Systems.GCTutorialSystem));
            var map = (BaseSystem)Bare(typeof(Xenonauts.Strategy.Systems.Tutorials.StrategyTutorialSystem));
            foreach (BaseSystem s in new[] { battle, map }) { AccessTools.Field(typeof(BaseSystem), "_enabled").SetValue(s, true); }
            MethodInfo loaded = AccessTools.Method(battle.GetType(), "DisableTutorialSystemOnLoad"), tick = AccessTools.Method(map.GetType(), "BlockInputByDefault");
            Action<MethodInfo, BaseSystem> run = (m, s) => m.Invoke(s, m.GetParameters().Select(p => (object)null).ToArray());
            Func<MethodInfo, BaseSystem, bool> own = (m, s) => { try { run(m, s); return false; } catch (TargetInvocationException) { return true; } }; // the game's own code needs a campaign
            Check("the tutorial is the game's own when alone", own(loaded, battle) && own(tick, map) && battle.Enabled && map.Enabled, "changed");
            FieldInfo at = AccessTools.Field(typeof(BaseSystem), "<World>k__BackingField");
            at.SetValue(map, _host); // any world but the copy, which is _guest since Sync()
            with("Active", () => Check("a friend's own tutorial map is left alone", own(tick, map) && map.Enabled, "switched off"));
            at.SetValue(map, _guest);
            with("Active", () => { run(loaded, battle); run(tick, map); });
            Check("the tutorial is off on the friend's copy", !battle.Enabled && !map.Enabled, "battle " + battle.Enabled + ", map " + map.Enabled);
        }
        finally { h.UnpatchAll("scenario-check"); }

        // A new full copy settles what the world check had given up on.
        object left = Mod("DriftWatch").GetField("_left", Any).GetValue(null);
        left.GetType().GetMethod("Add").Invoke(left, new object[] { 5L });
        Mod("DriftWatch").GetMethod("NoteGuestReady", Any).Invoke(null, null);
        Check("a new copy clears the list of values that differ", !((IEnumerable)left).Cast<object>().Any(), "still there");
    }
}
