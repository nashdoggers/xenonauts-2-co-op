#if X2COOP_PROBES
// Xenonauts 2 Co-op: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using HarmonyLib;
using UnityEngine;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Components.Personnel;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;

namespace X2Coop.Orders
{
    /// <summary>
    /// Host: -x2coop.twoBases=ms starts a new campaign as the main menu does, clicks through the intro and gives both bases
    /// a name and a place in the game's own screen. twoBasesLate=1 uses the F6 button in the running campaign instead,
    /// twoBasesSkip=1 turns the second base down, twoBasesHoldMs leaves the second question on screen for a picture.
    /// </summary>
    internal static class SecondBaseProbe
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static IEnumerator<float> _run;
        private static float _next = -1f;

        internal static void Tick(float now)
        {
            int after = DebugSettings.GetInt("twoBases", 0);
            if (after > 0) { Trace(); }
            if (after <= 0 || (_next < 0f && !ScreenGuard.IsOnStrategy && !AtMenu)) { return; }
            if (_next < 0f) { _next = now + after / 1000f; }
            if (now < _next || _run == null && (_run = Run()) == null) { return; }
            try { _next = _run.MoveNext() ? now + _run.Current : float.MaxValue; }
            catch (Exception ex) { _next = float.MaxValue; Log.Exception("dev: two bases", ex); }
        }

        private static IEnumerator<float> Run()
        {
            World old = ScreenGuard.StrategyWorld;
            bool late = DebugSettings.GetInt("twoBasesLate", 0) != 0;
            if (!late)
            {
                var p = NewGameParameters.Prototypes.NewGame("Two Bases", XenonautsConstants.DifficultyConfigs.DEFAULT, false, false, false, false, false);
                bool taken = false; // refused while another screen is still opening
                for (int i = 0; i < 240 && !(taken = XenonautsMain.Instance.ScreenManager.RequestMoveTo(GameScreens.Strategy, p, true)); i++) { yield return 0.5f; }
                Log.Info("dev: two bases, new campaign " + taken + (AtMenu ? " from the main menu" : ""));
                yield return 2f;
                for (int i = 0; i < 240 && (ScreenGuard.StrategyWorld == null || ReferenceEquals(ScreenGuard.StrategyWorld, old) || !ScreenGuard.StrategyWorld.Initialized || Talk() || Shown("Strategy.UI.Elements.StrategyIntroElement") == null); i++) { yield return 0.5f; }
                yield return 2f;
                MonoBehaviour intro = Shown("Strategy.UI.Elements.StrategyIntroElement");
                Picture();
                Log.Info("dev: two bases, clicked through " + _clicks + " lines, intro " + (intro != null) + ", asked " + (SecondBase.Line ?? "-"));
                if (intro == null) { yield break; }
                intro.GetType().GetMethod("OnNextClicked", Any).Invoke(intro, null);
                for (int i = 0; i < 240 && (Talk() || Shown(typeof(GeoscapeBaseBuildElement).FullName) == null); i++) { yield return 0.25f; }
                Picture();
                Accept("Alpha", 0);
            }
            else { AccessTools.Method(typeof(SecondBase), "Ask").Invoke(null, new object[] { ScreenGuard.StrategyWorld }); }
            for (int i = 0; i < 240 && (Talk() || SecondBase.Line == null || Shown(typeof(GeoscapeBaseBuildElement).FullName) == null); i++) { yield return 0.25f; }
            Picture();
            Log.Info("dev: two bases, second question: " + (SecondBase.Line ?? "none") + " at " + Now);
            Census();
            yield return 0.5f + DebugSettings.GetInt("twoBasesHoldMs", 0) / 1000f;
            var screen = (GeoscapeBaseBuildElement)Shown(typeof(GeoscapeBaseBuildElement).FullName);
            if (DebugSettings.GetInt("twoBasesSkip", 0) != 0) { Log.Info("dev: two bases, skip " + screen.DiscardAndDismiss()); }
            else { Accept("Bravo", 1); }
            for (int i = 0; i < 6; i++)
            {
                yield return 1.5f;
                Talk();
                Picture();
                Log.Info("dev: two bases, " + Now + ", told " + (SecondBase.Line ?? "-") + ", F6 offers it " + SecondBase.PanelVisible());
            }
            Census();
            for (int i = 0; Probes.PhotoProbe.On && i < 400; i++) { yield return 0.3f; Talk(); } // no window stays in the picture
            yield return 60f;
            Census();
        }

        private static string _last;

        /// <summary>One line whenever the campaign's screen changes, or somebody starts or stops talking.</summary>
        private static void Trace()
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null || w.Disposed || !w.Initialized) { return; }
            string now = Now + (SecondBase.Talking(w) ? ", talking" : "") + ", bases " + w.GetSystem<GeoBaseSystem>().GetAliveGeoBasesFamily().Count() + ", line " + (SecondBase.Line ?? "-");
            if (now != _last) { Log.Info("dev: two bases, now " + now); }
            _last = now;
        }

        private static int _clicks, _seen;

        private static bool IsWindow(Type t)
        {
            if (t.Name == "StrategyIntroElement") { return false; }
            for (; t != null; t = t.BaseType) { if (t.Name == "StrategyModalElement`1") { return true; } }
            return false;
        }

        /// <summary>Clicks on to the next line while the story is talking.</summary>
        private static bool Talk()
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null || !w.Initialized) { return false; }
            MonoBehaviour window = Resources.FindObjectsOfTypeAll<MonoBehaviour>().FirstOrDefault(x => x.isActiveAndEnabled && IsWindow(x.GetType()));
            if (window != null && ++_seen > 8)
            {
                _seen = 0;
                Log.Info("dev: two bases, closed " + window.GetType().Name + " " + window.GetType().GetMethod("DiscardAndDismiss", Any, null, Type.EmptyTypes, null).Invoke(window, null));
            }
            if (!SecondBase.Talking(w)) { return false; }
            MonoBehaviour talk = Shown("Common.UI.Elements.CharacterDialogueElement");
            if (talk != null) { talk.GetType().GetMethod("NextCharacterDialogue", Any).Invoke(talk, null); _clicks++; }
            return true;
        }

        /// <summary>What the game shows: its state, the bases, the clock and every screen that is up.</summary>
        private static void Picture()
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null || !w.Initialized) { Log.Info("dev: two bases, no campaign yet, screen " + XenonautsMain.Instance.ScreenManager.CurrentScreen); return; }
            string up = string.Join(" ", Resources.FindObjectsOfTypeAll<MonoBehaviour>().Where(x => x.isActiveAndEnabled && x.GetType().Name.EndsWith("Element"))
                .Select(x => x.GetType().Name).Distinct().ToArray());
            Log.Info("dev: two bases, " + Now + ", bases " + w.GetSystem<GeoBaseSystem>().GetAliveGeoBasesFamily().Count() + ", asked " + (SecondBase.Line ?? "-") + ", up: " + up);
        }

        private static bool AtMenu
        {
            get { var m = XenonautsMain.Instance != null ? XenonautsMain.Instance.ScreenManager : null; return m != null && !m.IsTransitioning && m.CurrentScreen == GameScreens.MainMenu; }
        }

        private static string Now { get { return ScreenGuard.StrategyWorld.GetSystem<StrategyUISystem>().StateMachine.State.ToString(); } }

        private static MonoBehaviour Shown(string type)
        {
            return Resources.FindObjectsOfTypeAll(AccessTools.TypeByName(type)).Cast<MonoBehaviour>().FirstOrDefault(x => x.isActiveAndEnabled);
        }

        /// <summary>What happens when the name box of the game is accepted.</summary>
        private static void Accept(string name, int which)
        {
            World w = ScreenGuard.StrategyWorld;
            MonoBehaviour screen = Shown(typeof(GeoscapeBaseBuildElement).FullName);
            var bases = w.GetSystem<GeoBaseSystem>();
            var spots = new List<Vector2>();
            foreach (Entity c in w.FindAllEntitiesMatching(Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>()).OrderBy(e => e.ID))
            {
                Vector2 at = (Vector3)c.Position().value;
                if (bases.CanBuildGeoBaseHere(at, true).Succeeded) { spots.Add(at); }
            }
            Type click = typeof(GeoscapeBaseBuildElement).GetNestedTypes(BindingFlags.NonPublic).First(t => t.GetField("position", Any) != null);
            object it = Activator.CreateInstance(click, true);
            click.GetFields(Any).First(f => f.FieldType == typeof(GeoscapeBaseBuildElement)).SetValue(it, screen);
            click.GetField("params", Any).SetValue(it, AccessTools.Property(typeof(GeoscapeBaseBuildElement), "Params").GetValue(screen, null));
            click.GetField("position", Any).SetValue(it, spots[which * (spots.Count - 1)]);
            Log.Info("dev: two bases, " + name + " at " + spots[which * (spots.Count - 1)] + ", one of " + spots.Count);
            click.GetMethods(Any).First(m => m.DeclaringType == click && m.GetParameters().Length == 1).Invoke(it, new object[] { name });
        }

        private static void Census()
        {
            World w = ScreenGuard.StrategyWorld;
            Entity player = w.GetPlayer(XenonautsConstants.Players.XENONAUT);
            FundingReport money = w.GetSystem<FundingSystem>().GenerateFundingReport(player);
            Log.Info("dev: two bases, cash " + player.Cash().Value + " a month: in " + money.GetGrossIncome().Value + " out " + money.GetExpenses().Value + " net " + money.GetNetIncome().Value);
            foreach (Entity b in w.GetSystem<GeoBaseSystem>().GetAliveGeoBasesFamily())
            {
                Entity[] staff = b.HasAssignedPersonnel() ? b.AssignedPersonnel().Values.ToArray() : new Entity[0];
                Entity[] craft = b.Buildings().Values.Where(x => x.HasHangaredAircraft()).SelectMany(x => x.HangaredAircraft().Values).ToArray();
                Entity stores = global::Xenonauts.Common.Components.Item.InventoryEntityExtensions.GetSlot(b, global::Xenonauts.Common.Components.Item.MainBaseSlots.Stores()).GetOrDefault();
                Entity[] items = stores != null && stores.HasInventory() ? stores.Inventory().Values.ToArray() : new Entity[0];
                Log.Info("dev: two bases, base e=" + b.ID + " " + b.Name().value + " friend=" + w.FindGroup(SecondBase.Group).Contains(b)
                    + " buildings=[" + string.Join(" ", b.Buildings().Values.Select(x => x.Name().value + (x.HasBuildingStateMachine() && x.IsInBuildingStateMachine(BuildingStateMachineComponent.States.Constructing) ? ":unfinished" : "")).ToArray())
                    + "] people=[" + string.Join(" ", staff.GroupBy(x => x.DivisionType().value).Select(g => g.Key + ":" + g.Count()).ToArray())
                    + "] aircraft=[" + string.Join(", ", craft.Select(a => a.Name().value + " crew " + w.GetSystem<StrikeTeamSystem>().GetXenonautStrikeTeams(b)
                        .Where(t => t.ID == a.ID).Sum(t => StrikeTeamSystem.GetMembersOfStrikeTeam(t).Count())).ToArray())
                    + "] teams=" + string.Join("+", w.GetSystem<StrikeTeamSystem>().GetXenonautStrikeTeams(b).Select(t => StrikeTeamSystem.GetMembersOfStrikeTeam(t).Count().ToString()).ToArray())
                    + " stores=" + items.Length + " [" + string.Join(", ", items.GroupBy(x => x.HasName() ? (string)x.Name().value : "?").Select(g => g.Key + " x" + g.Count()).ToArray()) + "]");
            }
        }
    }
}
#endif
