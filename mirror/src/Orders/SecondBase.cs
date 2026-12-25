// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using Xenonauts;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Events;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Predicate = Strategy.Data.Predicates.Predicate;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;
using Triggers = Xenonauts.Strategy.Systems.StrategyUITriggers;

namespace X2Coop.Orders
{
    /// <summary>
    /// A campaign starts with two bases. When the host has placed the first one, the game's own map screen asks for a
    /// place for the friend's. It is free and gets what the first one got: the same finished buildings, as many people
    /// and the same aircraft. That set also costs nothing a month: a base costs about 955,000 and the starting income
    /// pays for one, so two would end the campaign. What is built, hired or bought later costs the usual.
    /// Host only; the guest receives it like any other base, and starts his screens there.
    /// </summary>
    internal static class SecondBase
    {
        /// <summary>The game's named groups are kept in the save and are part of what the guest gets.</summary>
        internal const string Group = "x2coop-friend";

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly string[] People = { "Scientists", "Engineers", "Soldiers" };

        private static FieldInfo _picked, _place;
        private static World _begun, _askIn;
        private static bool _fought; // a battle came between the first base and the question
        private static string _askBase; // which base was the first, to know the campaign again after a mission
        private static NewGameParameters _start;
        private static GeoscapeBaseBuildElement.Parameters _pick;
        private static string _name;
        private static Vector2 _at;
        private static bool _build, _layout, _open;
        private static int _calm;
        private static string _said;
        private static float _saidUntil;

        /// <summary>The line the host sees over the map, or null.</summary>
        internal static string Line
        {
            get
            {
                if (_said != null && Time.realtimeSinceStartup < _saidUntil) { return _said; }
                if (_askIn != null && ReferenceEquals(_askIn, Session.ScreenGuard.StrategyWorld) && !On(States.GeoscapeMain) && !On(States.GeoscapeBaseBuild))
                {
                    return On(States.GroundMissionInfoAny)
                        ? "Your friend's base comes next: close this window to choose a place for it. The mission stays on the map."
                        : "Your friend's base comes next: close this and return to the world map to choose a place for it.";
                }
                return _pick != null && On(States.GeoscapeBaseBuild)
                    ? "Now choose a place for your friend's base. It is free. Right click to skip it." : null;
            }
        }

        // ------------------------------------------------------------------ setup

        internal static void Apply(Harmony patcher)
        {
            Type click = typeof(GeoscapeBaseBuildElement).GetNestedTypes(BindingFlags.NonPublic)
                .FirstOrDefault(t => t.GetField("params", Any) != null && t.GetField("position", Any) != null);
            MethodInfo accept = click == null ? null : click.GetMethods(Any)
                .FirstOrDefault(m => m.DeclaringType == click && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
            MethodInfo build = typeof(GeoBaseSystem).GetMethod("BuildGeoBase", Any, null, new[] { typeof(Template) }, null);
            MethodInfo begin = AccessTools.Method(typeof(StrategyActorGenerationSystem), "GenerateStartingActors");
            if (accept == null || build == null || begin == null) { Log.Warn("second base: method not found, off"); return; }
            _picked = click.GetField("params", Any);
            _place = click.GetField("position", Any);
            patcher.Patch(begin, postfix: new HarmonyMethod(typeof(SecondBase), nameof(BeginPostfix)));
            patcher.Patch(build, new HarmonyMethod(typeof(SecondBase), nameof(BuildPrefix)), new HarmonyMethod(typeof(SecondBase), nameof(BuildPostfix)));
            patcher.Patch(accept, new HarmonyMethod(typeof(SecondBase), nameof(AcceptPrefix)));
            Log.Info("second base: patch-applied");
        }

        private static void BeginPostfix(StrategyActorGenerationSystem __instance, GameStartReport report)
        {
            _begun = __instance.World;
            _start = report.parameters;
            _askIn = null;
            _pick = null;
            _build = false;
        }

        private static void BuildPrefix(Template __0)
        {
            // The game gives every base but the first an empty plot.
            if (_layout) { __0.Add<BuildingsLink>(GeoBaseSystem.CreateStartingGeoBaseLayout().ToArray()); }
        }

        private static void BuildPostfix(GeoBaseSystem __instance)
        {
            World w = __instance.World;
            if (_layout || MirrorState.Mode != MirrorMode.Off || !ReferenceEquals(w, _begun) || _askIn != null || Bases(w).Length != 1) { return; }
            // The host's start file asks for it. Someone's own campaigns, played with the mod on, are left alone; F6 still offers it.
            if (DebugSettings.GetInt("secondBase", 0) == 0 || w.GetSystem<CampaignLogicSystem>().IsTutorial) { return; }
            _askIn = w;
            _askBase = Key(Bases(w)[0]);
            _fought = false;
            _calm = 0;
            UI.GuestHintView.Ensure();
        }

        private static string Key(Entity site) { return site.ID + " " + (site.HasName() ? site.Name().value : string.Empty); }

        /// <summary>The name was accepted. The game would open the new base now and ask for its lift.</summary>
        private static bool AcceptPrefix(object __instance, string __0)
        {
            if (_pick == null || !ReferenceEquals(_picked.GetValue(__instance), _pick)) { return true; }
            _pick = null;
            _name = __0;
            _at = (Vector2)_place.GetValue(__instance);
            _build = true;
            World w = Session.ScreenGuard.StrategyWorld;
            if (w != null) { w.QueueTrigger(Triggers.Hide); }
            return false;
        }

        // ------------------------------------------------------------------ asking

        /// <summary>Main thread, every frame.</summary>
        internal static void HostTick()
        {
            if (_pick != null)
            {
                // Closed in some other way, such as leaving the campaign: a base he pays for later is no gift.
                bool on = On(States.GeoscapeBaseBuild);
                if (_open && !on)
                {
                    // Skipped with a right click, Esc or the button. The game has a call for that, but never makes it.
                    if (On(States.GeoscapeMain)) { Say("Only one base for now. You can still place your friend's from F6."); Log.Info("second base: skipped"); }
                    _pick = null;
                }
                _open = on;
            }
            if (_askIn == null && !_build) { return; }
            World w = Session.ScreenGuard.StrategyWorld;
            if (MirrorState.Mode != MirrorMode.Off) { _askIn = null; _build = false; return; }
            if (w == null || w.Disposed || !w.Initialized || !Session.SaveStreamer.WorldReady(w)) // in a battle, or something is loading
            {
                _build = false;
                if (_askIn != null && Battle.BattleWatch.Current != null) { _fought = true; }
                return;
            }
            if (_askIn != null && !ReferenceEquals(w, _askIn))
            {
                // Back from the first mission the campaign is a new world. One that was loaded or started instead is not asked.
                Entity[] now = Bases(w);
                if (!_fought || now.Length != 1 || Key(now[0]) != _askBase) { _askIn = null; _build = false; return; }
                _askIn = w;
                _fought = false;
                _calm = 0;
            }
            // Between two steps of the world: a change made during one would only be queued.
            if (w.IsMutationDelayed()) { return; }
            if (_build)
            {
                _build = false;
                try { Build(w); }
                catch (Exception ex) { Say("Something went wrong with your friend's base."); Log.Exception("second base", ex); }
                return;
            }
            _calm = On(States.GeoscapeMain) && !Talking(w) ? _calm + 1 : 0;
            // The window of the first mission opens in the same moment as the first base. The question waits behind it, also through the mission itself.
            if (_calm < 3) { return; }
            Ask(w);
        }

        private static void Ask(World w)
        {
            _askIn = null; // the button in F6 answers it too
            if (Bases(w).Length != 1) { return; }
            UI.GuestHintView.Ensure();
            _said = null;
            _open = false;
            _pick = new GeoscapeBaseBuildElement.Parameters(true, b => { }, () => Predicate.Success(), () => { });
            w.QueueTrigger(Triggers.Build, _pick);
            Log.Info("second base: asked for a place");
        }

        private static void Say(string text) { _said = text; _saidUntil = Time.realtimeSinceStartup + 7f; UI.GuestHintView.Ensure(); }

        internal static bool PanelVisible()
        {
            World w = MirrorState.Mode == MirrorMode.Off ? Session.ScreenGuard.StrategyWorld : null;
            // A world is announced before its systems are ready. The tutorial has its own plan for the player.
            return w != null && w.Initialized && Bases(w).Length == 1 && !w.GetSystem<CampaignLogicSystem>().IsTutorial;
        }

        internal static void DrawPanel()
        {
            GUILayout.Label("A free second base for your friend, with the same buildings, people and aircraft as the one you started with. "
                + "None of that costs anything a month.");
            if (_pick != null && On(States.GeoscapeBaseBuild)) { GUILayout.Label("Choose a place on the map. Right click to skip it."); return; }
            if (!On(States.GeoscapeMain)) { GUILayout.Label("Go to the world map to place it."); return; }
            if (GUILayout.Button("Place your friend's base")) { Ask(Session.ScreenGuard.StrategyWorld); }
        }

        /// <summary>The story's conversations lie over the map without changing its state.</summary>
        internal static bool Talking(World w)
        {
            var talk = w.GetSystem<Xenonauts.Common.UI.Systems.CharacterDialogueSystem>();
            return talk != null && talk.IsHandlingDialogue;
        }

        private static bool On(States state)
        {
            World w = Session.ScreenGuard.StrategyWorld;
            StrategyUISystem ui = w != null ? w.GetSystem<StrategyUISystem>() : null;
            return ui != null && ui.StateMachine != null && ui.StateMachine.State == state;
        }

        private static Entity[] Bases(World w) { return w.GetSystem<GeoBaseSystem>().GetAliveGeoBasesFamily().ToArray(); }

        // ------------------------------------------------------------------ building

        private static void Build(World w)
        {
            Entity[] before = Bases(w);
            if (before.Length != 1) { return; }
            // A campaign that was loaded no longer knows what it began with: then what a new one begins with.
            NewGameParameters start = ReferenceEquals(w, _begun) && _start != null ? _start
                : NewGameParameters.Prototypes.NewGame("x", XenonautsConstants.DifficultyConfigs.DEFAULT, false, false, false, false, false);
            Entity player = w.GetPlayer(XenonautsConstants.Players.XENONAUT), site;
            // The game offers the region's name for both. Every list shows only the name.
            if (before[0].HasName() && string.Equals(before[0].Name().value, _name, StringComparison.OrdinalIgnoreCase)) { _name += " 2"; }
            _layout = true;
            try { site = w.GetSystem<GeoBaseSystem>().BuildGeoBase(_name, _at); }
            finally { _layout = false; }
            site.JoinGroup(Group, true);
            // Losing the oldest base is the end of the campaign, and the map opens on it: that stays the host's.
            if (before[0].HasCreationTime() && (!site.HasCreationTime() || site.CreationTime().value <= before[0].CreationTime().value))
            {
                site.AddCreationTime(before[0].CreationTime().value.AddMinutes(1));
            }

            var maker = w.GetSystem<StrategyActorGenerationSystem>();
            var soldiers = new Entity[0];
            var gift = new List<Entity>(site.Buildings().Values);
            int people = 0;
            // Soldiers the player asked for by name in the settings already serve in the first base.
            var settings = Common.Screens.GlobalGameMain.Instance.SettingsManager.Get<Xenonauts.Common.Settings.GeneralSettings>();
            string names = settings.StartingSoldiers;
            settings.StartingSoldiers = string.Empty;
            try
            {
                foreach (string kind in People)
                {
                    Entity[] fresh = New(w, "Starting" + kind, () => AccessTools.Method(typeof(StrategyActorGenerationSystem), "GenerateStarting" + kind)
                        .Invoke(maker, new object[] { start, w, player }));
                    if (fresh.Length > 0) { w.HandleEvent(HirePersonnelCommand.Direct(site, fresh, true, false)); }
                    people += fresh.Length;
                    gift.AddRange(fresh);
                    if (kind == "Soldiers") { soldiers = fresh; }
                }
            }
            finally { settings.StartingSoldiers = names; }

            var planes = w.GetSystem<XenonautAircraftSystem>();
            Entity[] craft = New(w, "StartingAircraft", () => planes.GenerateStartingAircraft(new GameStartReport { parameters = start }));
            Entity[] hangars = site.Buildings().Values.Where(b => b.HasAircraftCapacity()).ToArray();
            for (int i = 0; i < craft.Length && i < hangars.Length; i++) { planes.RequisitionAircraft(player, hangars[i], craft[i], true, false); }
            gift.AddRange(craft);
            foreach (Entity e in gift) { if (e.HasExpense()) { e.AddExpense(0f); } }
            int aboard = Board(w, site, hangars, soldiers.ToList());

            Say("Your friend's base is ready.");
            Log.Info("second base: built e=" + site.ID + " buildings=" + site.Buildings().Values.Count() + " people=" + people
                + " aircraft=" + craft.Length + "/" + hangars.Length + " aboard=" + aboard);
        }

        private static Entity[] New(World w, string group, Action make)
        {
            var before = new HashSet<Entity>(w.FindGroup(group));
            make();
            return w.FindGroup(group).Where(e => !before.Contains(e)).ToArray();
        }

        /// <summary>As StrikeTeamSystem.AssignStartingSoldiersToStartingDropship, which would also take people of the first base.</summary>
        private static int Board(World w, Entity site, Entity[] hangars, List<Entity> left)
        {
            var teams = w.GetSystem<StrikeTeamSystem>();
            int aboard = 0;
            foreach (Entity ship in hangars.SelectMany(h => h.HasHangaredAircraft() ? h.HangaredAircraft().Values.ToArray() : new Entity[0]))
            {
                if (!ship.HasInventorySlots()) { continue; }
                foreach (Entity crew in ship.GetSlots(AircraftSlots.Crew()).Where(c => c.HasInventory()).ToArray())
                {
                    Entity[] seats = crew.Inventory().Values.ToArray();
                    for (int i = 0; i < seats.Length; i++)
                    {
                        Entity who = left.FirstOrDefault(s => s.PreferredStrikeTeamSlot().value == i + 1) ?? left.FirstOrDefault(s => s.PreferredStrikeTeamSlot().value == -1);
                        if (who == null) { continue; }
                        left.Remove(who);
                        teams.AssignActorToStrikeTeamSlot(who, seats[i], site, MainBaseSlots.Stores(), true, true);
                        aboard++;
                    }
                }
            }
            return aboard;
        }
    }
}
