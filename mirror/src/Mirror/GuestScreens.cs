// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using Common.FSM.Events;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Xenonauts.Strategy.UI.Elements.Project.Engineering;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;
using Triggers = Xenonauts.Strategy.Systems.StrategyUITriggers;

namespace X2Coop.Mirror
{
    /// <summary>
    /// What the guest may do with the game's own screens. Looking is allowed; anything
    /// that would change the campaign is refused with a short hint, and popups that need
    /// a decision show "Waiting for the host" instead of opening.
    ///
    /// Four layers, outermost first:
    ///   1. Screens (UIPickGate asks <see cref="Refuse"/> for every UI trigger).
    ///   2. Buttons (<see cref="Buttons"/>): the handler is skipped before it runs.
    ///   3. State machines: a local click cannot start or finish an activity (missions,
    ///      air battles, transfers), building, power slot or supporter.
    ///   4. MirrorFirewall, which drops whatever is left and reports it here so the
    ///      player still gets a hint.
    ///
    /// Features that turn a click into a request to the host: patch the same handler and
    /// return false. These prefixes run last, so they are then skipped. To open a refused
    /// screen on the guest, call <see cref="Allow"/>.
    /// </summary>
    public static class GuestScreens
    {
        private const string Money = "Only the host can spend money";
        private const string People = "Only the host can hire, move or dismiss people";
        private const string Fly = "Only the host can give aircraft orders";
        private const string Mission = "Only the host can start missions";
        private const string Gear = "Only the host can change equipment";
        private const string Build = "Only the host can change buildings";
        private const string Queue = "Only the host can change projects";
        private const string Stores = "Only the host can sell or move items";
        private const string Speed = "The host controls the speed";
        private const string Other = "Only the host can change this";

        // Screens the guest cannot open. Everything not listed may be looked at.
        private static readonly Dictionary<States, string> Closed = new Dictionary<States, string>
        {
            { States.LoadMenu, null }, // IsClosed names the button
            { States.SaveMenu, "The host saves the campaign" },
            { States.ConstructBuilding, Build },
            { States.AircraftRequisition, Money },
            { States.EditLoadoutProfile, Gear },
            { States.SelectLoadoutProfile, Gear },
            { States.ArmorySoldierSelection, People },
            { States.AircraftSoldierSelection, People },
        };

        // Popups that wait for an answer. The host answers; the guest sees what for.
        private static readonly Dictionary<States, string> Decisions = new Dictionary<States, string>
        {
            { States.StrategyIntro, "start the campaign" },
            { States.GeoBaseDefence, "defend the base" },
            { States.AirUFOIntercepted, "decide on the interception" },
            { States.AirUFORetaliationIntercepted, "decide on the interception" },
            { States.AirSquadronIntercepted, "decide on the interception" },
            { States.AirLaunchControl, "launch aircraft" },
            { States.AirCombat, "finish the air battle" },
            { States.AirBingoFuel, "answer a low fuel report" },
            { States.AirTargetLost, "give a squadron new orders" },
            { States.AirTargetUndetected, "give a squadron new orders" },
            { States.AirDestinationReached, "give a squadron new orders" },
            { States.LaunchGCMission, "start the ground mission" },
        };

        // type, hint, methods. Names are checked at start; a missing one is logged.
        private static readonly string[][] Buttons =
        {
            new[] { "Xenonauts.Strategy.UI.GeoscapeMainElement", Speed, "SetSpeedTo" },
            new[] { "Strategy.UI.Elements.Geoscape.Modals.AbilityInfoElement", "Only the host can use abilities", "OnCastFirstPass", "OnCastFinalPass" },
            new[] { "Strategy.UI.Elements.Geoscape.Modals.SupporterInfoElement", "Only the host can deal with supporters", "OnEliminate", "OnRecruit" },
            new[] { "Strategy.UI.Elements.GroundMissionInfoElement", Mission, "OnAct", "OnActFinalPass" },
            new[] { "Xenonauts.Strategy.UI.AirUFOInfoElement", Fly, "OnIntercept" },
            new[] { "Xenonauts.Strategy.UI.AirSquadronInfoElement", Fly, "OnPatrolLocalArea", "OnReturnToBase", "OnSelectNewTarget" },
            new[] { "Xenonauts.Strategy.UI.AirSquadronInfoElement", "Only the host can start an air battle", "OnEngage" },
            new[] { "Strategy.UI.Elements.Project.PersonnelTransferElement", People, "OnAddToTransfer", "OnRemoveFromTransfer", "OnTransfer", "OnSetDestinationGeoBase" },
            new[] { "Xenonauts.Strategy.UI.Elements.Project.ProjectRecruitElement", People, "HireFireOperation" },
            new[] { "Strategy.UI.Elements.Soldiers.SoldiersRecruitElement", People, "OnHire" },
            new[] { "Strategy.UI.Elements.Soldiers.SoldiersManageElement", People, "OnFire", "OnTransfer", "OnAssignedStrikeTeamChanged" },
            new[] { "Strategy.UI.Elements.Soldiers.SoldiersManageElement", Gear, "OnAssignedLoadoutProfileChanged" },
            new[] { "Xenonauts.Strategy.UI.SoldierInfoController", People, "AssignedStrikeTeamChanged" },
            new[] { "Xenonauts.Strategy.UI.Components.Project.ProjectInfoController", Queue, "OnProjectEnqueue" },
            new[] { "Xenonauts.Strategy.UI.Elements.Project.Research.ResearchQueueElement", Queue, "EnqueueProject" },
            new[] { "Xenonauts.Strategy.UI.Elements.Project.Engineering.EngineeringQueueElement", Queue, "EnqueueProject" },
            new[] { "Xenonauts.Strategy.UI.Components.Project.ProjectQueueRowController", Queue, "OnDeltaQuantity", "OnQuantityLeftEndEdit", "OnProjectDequeue", "OnProjectTaskMoveUp", "OnProjectTaskMoveDown" },
            new[] { "Xenonauts.Strategy.UI.Elements.BaseStoresSellElement", Stores, "OnSellSelected", "SellSelected", "OnSellJunk" },
            new[] { "Xenonauts.Strategy.UI.BaseStoresTransferElement", Stores, "OnTransfer", "OnSetDestinationGeoBase" },
            new[] { "Xenonauts.Strategy.UI.GridBuildingController", Build, "OnLeftClick", "OnRightClick" },
            new[] { "Xenonauts.Strategy.UI.HangarGridBuildingController", Build, "OnRightClick" },
            new[] { "Xenonauts.Strategy.UI.Components.BuildingPersonnelSlotController", People, "OnLeftClick", "OnRightClick" },
            new[] { "Xenonauts.Strategy.UI.MainBaseElement", "Only the host can rename the base", "<OnCreate>b__108_0" },
            new[] { "Xenonauts.Strategy.UI.AircraftOverviewElement", Money, "OnRequisitionAircraft" },
            new[] { "Xenonauts.Strategy.UI.AircraftEditorElement", Money, "OnRushReplace" },
            new[] { "Xenonauts.Strategy.UI.AircraftEditorElement", People, "OnAssignSoldierToSlot", "OnClearSoldierFromSlot", "OnSlotBeginDrag", "OnSlotDrag", "OnSlotEndDrag", "RotateLeft", "RotateRight" },
            new[] { "Xenonauts.Strategy.UI.Components.AircraftInfoController", "Only the host can move or dismiss aircraft", "OnRelocateAircraft", "OnDisbandAircraft" },
            new[] { "Xenonauts.Strategy.UI.Components.AircraftInfoController", "Only the host can rename aircraft", "<OnCreate>b__73_0" },
            new[] { "Xenonauts.Strategy.UI.Components.AircraftInfoController", People, "<OnCreate>b__73_13" }, // the order of the seats
            // May this seat be dragged? Skipped, the answer is no. Refusing only the drop left the numbers mixed up on screen.
            new[] { "Xenonauts.Strategy.UI.Components.AircraftInfoController+<>c", People, "<OnCreate>b__73_9" },
            new[] { "Xenonauts.Strategy.UI.ArmoryElement+<>c", People, "<OnCreate>b__72_11" },
            new[] { "Strategy.UI.Components.XenonautAircraftController", Gear, "ShowEquipmentSelection", "OnEquipEmpty", "OnSwapEquipment" },
            new[] { "Xenonauts.Strategy.UI.ArmoryElement", People, "OnFillStrikeTeamButton", "<OnCreate>b__72_15" },
            new[] { "Xenonauts.Strategy.UI.SoldierEditorElement", Gear, "OnEditLoadoutProfile", "OnEquipLoadoutProfile", "OnUpdateLoadoutProfile", "OnSelectLoadoutProfile" },
            new[] { "Xenonauts.Strategy.UI.Components.Armory.ArmoryInventoryController", Gear, "TryFitItemInActor", "UnityEngine.EventSystems.IDropHandler.OnDrop" },
            new[] { "Xenonauts.Strategy.UI.Components.Armory.ArmoryInventorySlotWithSizeController", Gear, "OnItemRightClick" },
            new[] { "Xenonauts.Strategy.UI.Components.Armory.ArmoryInventorySlotWithSizeDropdownController", Gear, "OnDropdownValueChanged" },
            new[] { "Xenonauts.Strategy.UI.Components.Inventory.ArmoryItemController", Gear, "OnEndDrag" },
            new[] { "Xenonauts.Strategy.Systems.StrikeTeamSystem", People, "AssignActorToStrikeTeamSlot", "UnAssignActorFromStrikeTeam" },
            new[] { "Xenonauts.Common.UI.Elements.AbstractPauseMenuElement`1[[Xenonauts.Strategy.Systems.StrategyUIStates]]", Other, "SkipTutorial" },
            new[] { "Xenonauts.Common.UI.Elements.AbstractPauseMenuElement`1[[Xenonauts.UI.GroundCombatUIState]]", Other, "SkipTutorial" },
        };

        private static readonly Dictionary<MethodBase, string> ButtonHints = new Dictionary<MethodBase, string>();
        private static readonly HashSet<States> Opened = new HashSet<States>();
        private static readonly Dictionary<string, int> LastLog = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>Things refused this session.</summary>
        public static long Refusals;
        /// <summary>Popups closed because the host had already moved on.</summary>
        public static long PopupsClosed;

        /// <summary>The handlers this class skips on the guest.</summary>
        internal static ICollection<MethodBase> Guarded { get { return ButtonHints.Keys; } }

        /// <summary>Text to draw for the guest, or null.</summary>
        public static string Text
        {
            get
            {
                if (_hint != null && Time.realtimeSinceStartup < _hintUntil) { return _hint; }
                return Orders.MapPick.Line ?? Battle.BattleClicks.Line ?? _waiting;
            }
        }

        private static string _hint, _waiting;
        private static float _hintUntil, _lastInput = -10f, _nextSweep;
        private static DateTime _waitingClock;

        private struct Popup { internal World Map; public TriggerCommand<Triggers> Command; public States State; public float Since; public DateTime Clock; }
        private static readonly List<Popup> FromHost = new List<Popup>();

        /// <summary>For features that give the guest a working version of a refused screen.</summary>
        public static void Allow(States state) { Opened.Add(state); }

        // ------------------------------------------------------------------ setup

        public static void Apply(Harmony patcher)
        {
            int done = 0, want = 0;
            foreach (string[] row in Buttons)
            {
                Type type = ButtonType(row[0]);
                for (int i = 2; i < row.Length; i++)
                {
                    want++;
                    int n = 0;
                    try
                    {
                        foreach (MethodInfo m in type == null ? new List<MethodInfo>() : AccessTools.GetDeclaredMethods(type))
                        {
                            if (m.Name != row[i] || m.IsAbstract || m.ContainsGenericParameters) { continue; }
                            ButtonHints[m] = row[1];
                            patcher.Patch(m, prefix: Last(nameof(ButtonPrefix)));
                            n++;
                        }
                    }
                    catch (Exception ex) { Log.Exception("guest-ui patch " + row[0] + "." + row[i], ex); }
                    if (n > 0) { done++; } else { Log.Warn("guest-ui: not guarded, method missing: " + row[0] + "." + row[i]); }
                }
            }
            // The game greys out the soldier editor itself when these say so. Only screens ask.
            foreach (string name in new[] { "IsReadOnlyActor", "IsReadOnlyStrikeTeam", "IsReadOnlyStrikeTeamSlot" })
            {
                want++;
                if (Patch(patcher, AccessTools.Method(typeof(StrikeTeamSystem), name), prefix: nameof(ReadOnlyPrefix))) { done++; }
            }
            // Notification and GeoscapeInteract only open popups. The others run the campaign.
            foreach (MethodInfo m in typeof(Entity).GetMethods())
            {
                if (m.DeclaringType != typeof(Entity) || m.ReturnType != typeof(Entity)
                    || !m.Name.StartsWith("Trigger", StringComparison.Ordinal) || !m.Name.EndsWith("StateMachine", StringComparison.Ordinal)
                    || m.Name.Contains("Notification") || m.Name.Contains("GeoscapeInteract")) { continue; }
                want++;
                if (Patch(patcher, m, prefix: nameof(StateMachinePrefix))) { done++; }
            }
            // The base screen builds a throwaway copy of each building to see if it is unlocked.
            want++;
            if (Patch(patcher, AccessTools.Method(typeof(Xenonauts.Strategy.UI.MainBaseElement), "<OnEnter>b__109_5"),
                prefix: nameof(ScratchPrefix), finalizer: nameof(ScratchFinalizer))) { done++; }
            // The mission window rolls the battle map with this PC's dice and keeps it inside the mission.
            want++;
            if (Patch(patcher, AccessTools.DeclaredMethod(typeof(global::Strategy.UI.Elements.GroundMissionInfoElement), "OnEnter"),
                prefix: nameof(MapPrefix), finalizer: nameof(MapFinalizer))) { done++; }
            // Which base is on screen is a component in the world, so it would follow the host's view.
            Type nav = typeof(Xenonauts.Strategy.UI.GeoBaseNavBarController);
            Type navLambdas = AccessTools.Inner(nav, "<>c");
            want += 5;
            if (Patch(patcher, AccessTools.Method(typeof(Xenonauts.Strategy.UI.GeoscapeMainElement), "<OnEnter>b__61_0"), prefix: nameof(MapBasePrefix))) { done++; }
            if (Patch(patcher, AccessTools.Method(typeof(GeoBaseSystem), "SetSelectedGeoBase"), prefix: nameof(SetBasePrefix))) { done++; }
            if (Patch(patcher, AccessTools.Method(typeof(GeoBaseSystem), "GetSelectedGeoBase"), prefix: nameof(GetBasePrefix))) { done++; }
            if (Patch(patcher, AccessTools.Method(nav, "<OnCreate>b__8_10"), prefix: nameof(NavClickPrefix))) { done++; }
            if (Patch(patcher, navLambdas == null ? null : AccessTools.Method(navLambdas, "<OnCreate>b__8_7"), prefix: nameof(NavShowPrefix))) { done++; }
            // Dragging a row of the engineering queue. Research has no dragging.
            want++;
            if (Patch(patcher, AccessTools.DeclaredMethod(typeof(EngineeringQueueElement), "OnEnter"), prefix: nameof(QueueDragPrefix))) { done++; }
            // The first-time tips are entities: the guest could open them but never close them.
            want += 2;
            Type tips = typeof(Xenonauts.Common.Tutorials.TutorialNotificationSystem);
            if (Patch(patcher, AccessTools.Method(tips, "MoveToMain"), prefix: nameof(TipsPrefix))) { done++; }
            if (Patch(patcher, AccessTools.Method(tips, "ShowTutorialNotification",
                new[] { typeof(Common.Content.AssetReference<Template>) }), prefix: nameof(TipsPrefix))) { done++; }
            // The tutorial's script locks the mouse and keys and lifts that step by step. It cannot run on a copy, so the lock would stay.
            want += 2;
            if (Patch(patcher, AccessTools.Method(typeof(GroundCombat.Systems.GCTutorialSystem), "DisableTutorialSystemOnLoad"), prefix: nameof(BattleTutorialPrefix))) { done++; }
            if (Patch(patcher, AccessTools.Method(typeof(Xenonauts.Strategy.Systems.Tutorials.StrategyTutorialSystem), "BlockInputByDefault"), prefix: nameof(MapTutorialPrefix))) { done++; }
            // A screen that throws while it opens or closes stops the whole campaign view for good.
            want += 2;
            Type fsm = typeof(StrategyUISystem);
            while (fsm != null && !(fsm.IsGenericType && fsm.Name.StartsWith("UIStateSystem", StringComparison.Ordinal))) { fsm = fsm.BaseType; }
            if (Patch(patcher, fsm == null ? null : AccessTools.DeclaredMethod(fsm, "EnterStateListener"), prefix: null, finalizer: nameof(EnterFinalizer))) { done++; }
            if (Patch(patcher, fsm == null ? null : AccessTools.DeclaredMethod(fsm, "ExitStateListener"), prefix: null, finalizer: nameof(ExitFinalizer))) { done++; }
            // The Armory lists the aircraft and people of the moment it was opened. The host may sell or dismiss one meanwhile.
            want += 8;
            if (Patch(patcher, AccessTools.Method(typeof(StrikeTeamSystem), "GetStrikeTeamSlots"), prefix: nameof(SeatsPrefix))) { done++; }
            foreach (string name in new[] { "SetTargetSlot", "<OnCreate>b__72_18" }) // the last: double click on a seat
            {
                if (Patch(patcher, AccessTools.Method(typeof(ArmoryElement), name), prefix: nameof(ArmorySeatPrefix))) { done++; }
            }
            if (Patch(patcher, AccessTools.Method(typeof(ArmoryElement), "OnTargetStrikeTeamChanged"), prefix: nameof(ArmoryTabPrefix))) { done++; }
            foreach (string name in new[] { "SetTargetActor", "NextSoldier", "PreviousSoldier", "<OnCreate>b__72_6" }) // the last: right click on a soldier
            {
                if (Patch(patcher, AccessTools.Method(typeof(ArmoryElement), name), prefix: nameof(ArmoryPrefix))) { done++; }
            }
            Log.Info("guest-ui: guarded " + done + "/" + want);
        }

        /// <summary>The game does the same on every loaded battle that is not a tutorial, before the first turn starts.</summary>
        private static bool BattleTutorialPrefix(BaseSystem __instance)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            __instance.Enabled = false;
            return false;
        }

        /// <summary>Only the copy's: a guest who comes from its own tutorial still has to take its own locks off.</summary>
        private static bool MapTutorialPrefix(BaseSystem __instance)
        {
            if (MirrorState.Mode == MirrorMode.Off || !ReferenceEquals(__instance.World, Session.SaveReceiver.MirrorWorld)) { return true; }
            __instance.Enabled = false;
            return false;
        }

        private static Type ButtonType(string name)
        {
            int generic = name.IndexOf("[[", StringComparison.Ordinal);
            if (generic < 0) { return AccessTools.TypeByName(name); }
            Type open = AccessTools.TypeByName(name.Substring(0, generic));
            Type arg = AccessTools.TypeByName(name.Substring(generic + 2).TrimEnd(']'));
            return open == null || arg == null ? null : open.MakeGenericType(arg);
        }

        private static HarmonyMethod Last(string name)
        {
            return new HarmonyMethod(AccessTools.Method(typeof(GuestScreens), name)) { priority = Priority.Last };
        }

        private static bool Patch(Harmony patcher, MethodBase target, string prefix, string finalizer = null)
        {
            try
            {
                if (target == null) { Log.Warn("guest-ui: method missing for " + (prefix ?? finalizer)); return false; }
                patcher.Patch(target, prefix: prefix == null ? null : Last(prefix),
                    finalizer: finalizer == null ? null : new HarmonyMethod(AccessTools.Method(typeof(GuestScreens), finalizer)));
                return true;
            }
            catch (Exception ex) { Log.Exception("guest-ui patch " + target, ex); return false; }
        }

        public static void Reset()
        {
            Refusals = PopupsClosed = 0;
            _hint = _waiting = null;
            FromHost.Clear();
            Redraw.Clear();
            LastLog.Clear();
            Scratch = 0;
            _viewBase = null;
            _viewId = -1;
            _given = false;
        }

        // ------------------------------------------------------------------ screens

        /// <summary>True when this UI trigger must not reach the guest's screens.</summary>
        internal static bool Refuse(TriggerCommand<Triggers> command)
        {
            object[] p = (command as IParameterizedTriggerCommand)?.Parameters;
            States? target = p != null && p.Length > 1 && p[1] is States ? (States)p[1] : (States?)null;
            switch (command.Trigger)
            {
                case Triggers.SelectTarget:
                    if (!Orders.AircraftButtons.PickTarget(p != null && p.Length > 0 ? p[0] : null)) { Hint(Fly); }
                    _mapStale = true;
                    return false; // UIPickGate drops it
                case Triggers.Build:
                    if (p != null && p.Length > 0 && p[0] is Xenonauts.Strategy.UI.GeoscapeBaseBuildElement.Parameters)
                    {
                        Hint("Only the host can place a base");
                        _mapStale = true;
                        return false; // UIPickGate drops it
                    }
                    return IsClosed(p != null && p.Length > 0 && p[0] is Xenonauts.Strategy.UI.AircraftRequisitionElement.Parameters
                        ? States.AircraftRequisition : States.ConstructBuilding);
                case Triggers.Edit:
                    return IsClosed(States.EditLoadoutProfile);
                case Triggers.Select:
                    if (p != null && p.Length > 0 && p[0] is Xenonauts.Strategy.UI.GeoBaseSelectionElement.Parameters)
                    {
                        return No("screen Select base", Stores); // only used to pick where to move things
                    }
                    return IsClosed(p != null && p.Length > 0 && p[0] is Xenonauts.Strategy.UI.SoldierSelectionElement.Parameters
                        ? States.ArmorySoldierSelection : States.SelectLoadoutProfile);
                case Triggers.MoveTo:
                    return target != null && IsClosed(target.Value);
                case Triggers.ShowModal:
                    if (target == null || IsClosed(target.Value)) { return target != null; }
                    bool local = Local;
                    if (PopupLink.Showing) // the host's popup, opened here on its word
                    {
                        FromHost.Add(new Popup { Command = command, State = target.Value, Since = Time.realtimeSinceStartup, Clock = Clock(), Map = Session.SaveReceiver.MirrorWorld });
                        return false;
                    }
                    if (PopupLink.Drop(target.Value, p[0], local))
                    {
                        LogOnce("told " + target, "guest-ui: popup " + target + " waits for the host's word");
                        return true;
                    }
                    if (Decisions.TryGetValue(target.Value, out string what) && !Opened.Contains(target.Value))
                    {
                        if (local) { return No("popup " + target, "Only the host can " + what); }
                        Refusals++;
                        _waiting = "Waiting for the host to " + what;
                        _waitingClock = Clock();
                        LogOnce("waiting " + target, "guest-ui: popup " + target + " left to the host");
                        return true;
                    }
                    if (!local && Hollow(p[0]))
                    {
                        LogOnce("hollow " + target, "guest-ui: popup " + target + " stays with the host, its content is not part of the campaign");
                        return true;
                    }
                    if (!local)
                    {
                        LogOnce("popup " + target, "guest-ui: popup " + target + " from the host");
                        FromHost.Add(new Popup { Command = command, State = target.Value, Since = Time.realtimeSinceStartup, Clock = Clock(), Map = Session.SaveReceiver.MirrorWorld });
                    }
                    return false;
            }
            return false;
        }

        /// <summary>
        /// The game never saves what some popups are about (the list of new projects, for one), so it
        /// does not reach the guest either, and such a popup throws when it opens.
        /// </summary>
        private static bool Hollow(object about)
        {
            bool any = false;
            for (Type t = about == null ? null : about.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType.IsValueType) { continue; }
                    if (f.GetValue(about) != null) { return false; }
                    any = true;
                }
            }
            return any;
        }

        private static bool IsClosed(States state)
        {
            if (Opened.Contains(state) || !Closed.TryGetValue(state, out string why)) { return false; }
            // The button that ends the session is called "Cancel" while the mod connects again.
            if (state == States.LoadMenu) { why = "Press F6, then " + UI.CoopPanel.StopLabel + ", before loading your own game"; }
            return No("screen " + state, why);
        }

        // ------------------------------------------------------------------ hints

        /// <summary>A key or mouse button was used just now, so what happens is the player's doing.</summary>
        private static bool Local
        {
            get { return !Replication.StateApplier.InScope && Time.realtimeSinceStartup - _lastInput < 0.5f; }
        }

        /// <summary>Counts as player input. Also used by the test probe.</summary>
        internal static void NoteInput() { _lastInput = Time.realtimeSinceStartup; }

        internal static void Hint(string text)
        {
            if (!Local) { return; }
            _hint = text;
            _hintUntil = Time.realtimeSinceStartup + 3.5f;
        }

        /// <summary>An answer from the host, which comes when the click is over. Longer words stay longer.</summary>
        internal static void Tell(string text) { _hint = text; _hintUntil = Time.realtimeSinceStartup + Mathf.Max(3.5f, text.Length * 0.06f); }

        /// <summary>MirrorFirewall dropped a change. If the player just clicked, say why nothing happened.</summary>
        internal static void NoteBlocked()
        {
            if (Battle.BattleClicks.Commanding) { return; } // a click there is an order; the battle says for itself what became of it
            if (_hint == null || Time.realtimeSinceStartup >= _hintUntil) { Hint(Other); }
        }

        private static bool No(string what, string why)
        {
            Refusals++;
            _mapStale = true;
            Hint(why);
            LogOnce(what, "guest-ui: refused " + what);
            return true;
        }

        private static void LogOnce(string key, string line)
        {
            int now = Environment.TickCount;
            if (LastLog.TryGetValue(key, out int last) && unchecked(now - last) < 5000) { return; }
            LastLog[key] = now;
            Log.Info(line);
        }

        // ------------------------------------------------------------------ popups

        /// <summary>Runs every frame on the guest (from MirrorFirewall.Tick).</summary>
        internal static void Tick()
        {
#if X2COOP_PROBES
            Probes.GuestTour.Tick();
#endif
            if (MirrorState.Mode == MirrorMode.Off) { return; }
            if (Input.anyKeyDown || Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1)) { NoteInput(); }
            float now = Time.realtimeSinceStartup;
            if (now < _nextSweep || !MirrorState.Active) { return; }
            if (_mapStale)
            {
                _mapStale = false;
                try { ReleaseMapButtons(); }
                catch (Exception ex) { Log.Exception("guest-ui map buttons", ex); }
            }
            while (Redraw.Count > 0)
            {
                object row = Redraw[Redraw.Count - 1];
                Redraw.RemoveAt(Redraw.Count - 1);
                // Filling in the row fires its own change event. Without the flag it would queue itself for ever.
                _releasing = true;
                try { AccessTools.Method(row.GetType(), "OnSetTarget").Invoke(row, null); }
                catch (Exception ex) { Log.Exception("guest-ui redraw", ex); }
                finally { _releasing = false; }
            }
            _nextSweep = now + 0.5f;
            UI.GuestHintView.Ensure();
            World map = Session.SaveReceiver.MirrorWorld;
            StrategyUISystem screens = map != null && !map.Disposed ? map.GetSystem<StrategyUISystem>() : null;
            // The host may place it while the guest is here. Not under an open base screen.
            if (screens != null && (!HasOwnBase || (!_given && Current(screens) == States.GeoscapeMain))) { StartAtOwnBase(map); }
            DateTime clock = Clock();
            // An earlier clock is another save: what was waited for there is gone.
            if (_waiting != null && (clock < _waitingClock || clock - _waitingClock > TimeSpan.FromMinutes(1))) { _waiting = null; }
            float keep = DebugSettings.GetInt("guestPopupMs", 30000) / 1000f;
            for (int i = FromHost.Count - 1; i >= 0; i--)
            {
                // The host's clock stops while a popup is open there, so a later clock means it was answered.
                Popup p = FromHost[i];
                // A battle or a fresh copy replaced the map it was opened on, and asking a dead map about it throws.
                if (p.Map == null || p.Map.Disposed || p.Map != Session.SaveReceiver.MirrorWorld) { FromHost.RemoveAt(i); continue; }
                if (Gone(p.Command) && DropQueued(Session.SaveReceiver.MirrorWorld?.GetSystem<StrategyUISystem>(), p)) { FromHost.RemoveAt(i); continue; }
                if (now - p.Since < keep || clock - p.Clock < TimeSpan.FromMinutes(1)) { continue; }
                FromHost.RemoveAt(i);
                try { ClosePopup(p); }
                catch (Exception ex) { Log.Exception("guest-ui close " + p.State, ex); }
            }
        }

        private static bool _mapStale, _releasing;

        // A refused button on the map stays pressed, because the screen it belongs to never opens.
        private static void ReleaseMapButtons()
        {
            Type map = typeof(Xenonauts.Strategy.UI.GeoscapeMainElement);
            foreach (UnityEngine.Object o in Resources.FindObjectsOfTypeAll(map))
            {
                var element = o as MonoBehaviour;
                if (element == null || !element.isActiveAndEnabled) { continue; }
                _releasing = true;
                try
                {
                    var actions = AccessTools.Field(map, "_togglesToState").GetValue(element) as System.Collections.IDictionary;
                    if (actions != null)
                    {
                        foreach (object toggle in actions.Values) { AccessTools.Property(toggle.GetType(), "isOn").SetValue(toggle, false, null); }
                    }
                    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(map))
                    {
                        if (m.Name == "UpdateHighlightOfTimeButtonsWhenSpeedChange") { m.Invoke(element, new object[m.GetParameters().Length]); }
                    }
                }
                finally { _releasing = false; }
            }
        }

        /// <summary>The mission a popup is about has left the campaign. Opened after that, the popup throws.</summary>
        private static bool Gone(TriggerCommand<Triggers> command)
        {
            object[] p = (command as IParameterizedTriggerCommand)?.Parameters;
            var about = p != null && p.Length > 0 ? p[0] as Xenonauts.Strategy.UI.Parameters.ActivityUIParameters : null;
            if (about == null) { return false; }
            Entity step = about.Activity;
            if (step == null || !step.IsAlive() || !step.HasActivityController()) { return true; }
            Entity mission = step.ActivityController().Value;
            return mission == null || !mission.IsAlive() || !mission.HasMission();
        }

        private static void ClosePopup(Popup p)
        {
            World world = Session.SaveReceiver.MirrorWorld;
            StrategyUISystem ui = world != null ? world.GetSystem<StrategyUISystem>() : null;
            if (ui == null || DropQueued(ui, p) || Current(ui) != p.State) { return; }
            PopupsClosed++;
            Log.Info("guest-ui: closed popup " + p.State + " (the host moved on)");
            world.QueueTrigger(Triggers.Hide);
        }

        private static bool DropQueued(StrategyUISystem ui, Popup p)
        {
            if (ui == null) { return false; }
            foreach (List<TriggerCommand<Triggers>> frame in Frames(ui))
            {
                if (!frame.Remove(p.Command)) { continue; }
                PopupsClosed++;
                Log.Info("guest-ui: dropped queued popup " + p.State + " (the host moved on)");
                return true;
            }
            return false;
        }

        private static readonly FieldInfo Stack = AccessTools.Field(typeof(StrategyUISystem), "_triggerQueueStack");

        internal static Stack<List<TriggerCommand<Triggers>>> Frames(StrategyUISystem ui)
        {
            return (Stack<List<TriggerCommand<Triggers>>>)Stack.GetValue(ui);
        }

        internal static States Current(StrategyUISystem ui) { return ui.StateMachine.State; }

        private static DateTime Clock()
        {
            try
            {
                Entity clock = Session.SaveReceiver.MirrorWorld?.FindTagged<Xenonauts.Strategy.Components.MainBase.GeoscapeClockTag>();
                return clock != null ? clock.GeoscapeDateTime().value : default(DateTime);
            }
            catch { return default(DateTime); }
        }

        // ------------------------------------------------------------------ patches

        private static bool OnMirror(World world)
        {
            return MirrorState.Active && !Replication.StateApplier.InScope
                && ReferenceEquals(world, Session.SaveReceiver.MirrorWorld);
        }

        // Rows whose dropdown shows a choice that was refused. Filled in again on the next sweep.
        private static readonly List<object> Redraw = new List<object>();

        private static bool ButtonPrefix(MethodBase __originalMethod, object __instance)
        {
            if (MirrorState.Mode == MirrorMode.Off || Replication.StateApplier.InScope) { return true; }
            if (_releasing) { return false; }
            if (__instance != null && __originalMethod.Name.EndsWith("Changed", StringComparison.Ordinal))
            {
                // The row fills in its own dropdown and ignores the event: not a click. A row and its
                // base class each have a list of that name, so it must be the one of this handler.
                FieldInfo own = AccessTools.Field(__originalMethod.DeclaringType, "_ignoreListeners");
                var ignore = own != null ? own.GetValue(__instance) as Stack<bool> : null;
                if (ignore != null && ignore.Count > 0 && ignore.Peek()) { return true; }
                var shown = __instance as Component;
                if (ignore != null && shown != null && shown.gameObject.activeInHierarchy && !Redraw.Contains(__instance)) { Redraw.Add(__instance); }
            }
            string why;
            if (!ButtonHints.TryGetValue(__originalMethod, out why)) { why = Other; }
            No("button " + __originalMethod.DeclaringType.Name + "." + __originalMethod.Name, why);
            return false;
        }

        private static void QueueDragPrefix(EngineeringQueueElement __instance)
        {
            __instance.projectQueueController.allowDragAndDropReOrder = MirrorState.Mode == MirrorMode.Off;
        }

        private static bool TipsPrefix() { return MirrorState.Mode == MirrorMode.Off; }

        private static Exception EnterFinalizer(Exception __exception, States __0)
        {
            if (__exception == null || MirrorState.Mode == MirrorMode.Off) { return __exception; }
            bool over = _missionOver;
            _missionOver = false;
            if (over) { Log.Info("guest-ui: screen " + __0 + " came too late, its mission is over"); }
            else { Log.Exception("guest-ui: screen " + __0 + " did not open", __exception); }
            World world = Session.SaveReceiver.MirrorWorld;
            if (world != null && __0 != States.GeoscapeMain && __0 != States.Geoscape && __0 != States.Setup)
            {
                _hint = over ? "That mission is already over" : "That screen could not be opened";
                _hintUntil = Time.realtimeSinceStartup + 3.5f;
                world.QueueTrigger(Triggers.MoveTo, (Common.UI.DataStructures.IUIParameters)null, States.GeoscapeMain);
            }
            return null;
        }

        private static Exception ExitFinalizer(Exception __exception, States __0)
        {
            if (__exception == null || MirrorState.Mode == MirrorMode.Off) { return __exception; }
            Log.Exception("guest-ui: screen " + __0 + " did not close cleanly", __exception);
            return null;
        }

        // ---- the guest's own choice of base. Never written to the world.

        private static Entity _viewBase;
        private static World _viewWorld; // its world: after a new copy of the map the base is dead, and a dead entity cannot be asked
        private static int _viewId = -1; // the same base has the same number in the next copy
        private static bool _given; // the base the host placed for him was picked for him once; after that his own choice counts

        private static bool HasOwnBase
        {
            get
            {
                return _viewWorld != null && ReferenceEquals(_viewWorld, Session.SaveReceiver.MirrorWorld)
                    && _viewBase != null && _viewBase.IsAlive()
                    // a base lost without a battle is still a live entity
                    && System.Linq.Enumerable.Contains(_viewWorld.GetSystem<GeoBaseSystem>().GetAliveGeoBasesFamily(), _viewBase);
            }
        }

        /// <summary>The base on his screens, for the F6 window to begin with. Null when there is none.</summary>
        internal static Entity ViewBase { get { return MirrorState.Active && HasOwnBase ? _viewBase : null; } }

        private static bool SetBasePrefix(GeoBaseSystem __instance, Entity __0)
        {
            if (!MirrorState.Active || !ReferenceEquals(__instance.World, Session.SaveReceiver.MirrorWorld)) { return true; }
            See(__instance.World, __0);
            return false;
        }

        private static void See(World world, Entity site)
        {
            _viewBase = site;
            _viewWorld = world;
            _viewId = site != null ? site.ID : -1;
        }

        /// <summary>The map screen picks the oldest base each time it opens. That is not the guest's choice.</summary>
        private static bool MapBasePrefix() { return !MirrorState.Active || !HasOwnBase; }

        /// <summary>The first time to the base the host placed for him, later back to the one he was looking at.</summary>
        internal static void StartAtOwnBase(World world)
        {
            GeoBaseSystem bases = world == null || world.Disposed ? null : world.GetSystem<GeoBaseSystem>();
            if (bases == null) { return; } // a battle has none
            Entity[] all = System.Linq.Enumerable.ToArray(bases.GetAliveGeoBasesFamily());
            Entity last = Array.Find(all, b => b.ID == _viewId);
            Entity friends = Array.Find(all, b => System.Linq.Enumerable.Contains(world.FindGroup(Orders.SecondBase.Group), b));
            Entity site = _given ? last ?? friends : friends ?? last;
            _given = friends != null; // another campaign may come without one, and get it later
            if (site == null || (HasOwnBase && ReferenceEquals(site, _viewBase))) { return; }
            See(world, site);
            Log.Info("guest-ui: starts at base e=" + site.ID);
        }

        private static bool GetBasePrefix(GeoBaseSystem __instance, ref Entity __result)
        {
            if (!MirrorState.Active || !HasOwnBase || !ReferenceEquals(__instance.World, _viewWorld)) { return true; }
            __result = _viewBase;
            return false;
        }

        private static bool NavClickPrefix(object __instance, bool __0, Entity __1)
        {
            if (!MirrorState.Active || !HasOwnBase) { return true; }
            if (!__0 || ReferenceEquals(__1, _viewBase)) { return false; }
            var go = AccessTools.Property(__instance.GetType(), "Target").GetValue(__instance, null) as Action<Entity>;
            if (go != null) { go(__1); }
            return false;
        }

        private static bool NavShowPrefix(object __0, Entity __1)
        {
            if (!MirrorState.Active || !HasOwnBase) { return true; }
            FieldInfo changed = AccessTools.Field(__0.GetType(), "onValueChanged");
            object toggle = AccessTools.Field(__0.GetType(), "toggle").GetValue(__0), keep = changed.GetValue(__0);
            changed.SetValue(__0, null);
            AccessTools.Property(toggle.GetType(), "isOn").SetValue(toggle, ReferenceEquals(__1, _viewBase), null);
            changed.SetValue(__0, keep);
            return false;
        }

        private static bool ReadOnlyPrefix(ref bool __result)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            __result = true;
            return false;
        }

        // ---- the Armory, after the host sold an aircraft or dismissed a soldier it still lists

        private static readonly FieldInfo ArmoryShips = AccessTools.Field(typeof(ArmoryElement), "_targetStrikeTeams"),
            ArmoryShip = AccessTools.Field(typeof(ArmoryElement), "_targetStrikeTeam"),
            ArmoryPeople = AccessTools.Field(typeof(ArmoryElement), "_availableActors");
        private static readonly MethodInfo ArmoryWorld = AccessTools.PropertyGetter(typeof(ArmoryElement), "World");
        private static float _armoryAgain;

        /// <summary>
        /// An aircraft that is gone has no seats. The game throws instead, which closes it, and not only after a click:
        /// the open page of a soldier who was on board asks again by itself.
        /// </summary>
        private static bool SeatsPrefix(Entity __0, ref IEnumerable<Entity> __result)
        {
            if (MirrorState.Mode == MirrorMode.Off || !ShipGone(__0)) { return true; }
            __result = new Entity[0];
            return false;
        }

        // Asked for what it must have: the game gives the number of a deleted thing to the next new one, which is alive.
        private static bool ShipGone(Entity ship) { return ship != null && ship.InventorySlots() == null; }

        private static string ArmoryGone(Entity ship, List<Entity> ships, List<Entity> people)
        {
            if (ShipGone(ship) || (ships != null && ships.Exists(ShipGone))) { return "An aircraft of this base is gone"; }
            // Only who has a rating gets on that list.
            return people != null && people.Exists(p => p == null || !p.HasCombatRating()) ? "A soldier of this base is gone" : null;
        }

        private static bool ArmoryPrefix(ArmoryElement __instance) { return ArmoryFresh(__instance, null); }

        /// <summary>The tab that goes dark says so too, also while the screen closes. The game does nothing then.</summary>
        private static bool ArmoryTabPrefix(ArmoryElement __instance, bool __1) { return !__1 || ArmoryFresh(__instance, null); }

        private static bool ArmorySeatPrefix(ArmoryElement __instance, Entity __0)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            if (__0 == null) { return false; } // a redraw that was still waiting when the screen closed; the game would throw
            Entity ship = __0.Carrier()?.Value?.InventorySlotOwner()?.Value;
            return ArmoryFresh(__instance, ship == null || ShipGone(ship) ? "An aircraft of this base is gone" : null);
        }

        /// <summary>False when the click must go nowhere, because the screen is out of date. It is then opened again.</summary>
        private static bool ArmoryFresh(ArmoryElement screen, string gone)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            var world = (World)ArmoryWorld.Invoke(screen, null);
            // While a new copy is on its way the old one is still on screen.
            if (world == null || (world != Session.SaveReceiver.MirrorWorld && world != Session.SaveReceiver.OldCopy)) { return true; }
            gone = gone ?? ArmoryGone((Entity)ArmoryShip.GetValue(screen), (List<Entity>)ArmoryShips.GetValue(screen), (List<Entity>)ArmoryPeople.GetValue(screen));
            if (gone == null) { return true; }
            StrategyUISystem ui = world.GetSystem<StrategyUISystem>();
            float now = Time.realtimeSinceStartup;
            // One click can come here several times, and a late redraw after the guest has left the Armory.
            if (now < _armoryAgain || ui == null || !ui.StateMachine.IsInState(States.Armory)) { return false; }
            _armoryAgain = now + 1f;
            Log.Info("guest-ui: the Armory opens again: " + gone);
            Tell(gone);
            ArmoryElement.Parameters fresh = null;
            try
            {
                Entity site = screen.TargetGeoBase;
                if (site != null && System.Linq.Enumerable.Contains(world.GetSystem<GeoBaseSystem>().GetAliveGeoBasesFamily(), site))
                {
                    fresh = new ArmoryElement.Parameters(world.GetSystem<StrikeTeamSystem>(), site, null, null, null, null, true);
                    if (ArmoryGone(null, fresh.TargetStrikeTeams, fresh.AvailableActors) != null) { fresh = null; }
                }
            }
            catch (Exception ex) { Log.Exception("guest-ui armory", ex); }
            if (fresh == null) { world.QueueTrigger(Triggers.MoveTo, (Common.UI.DataStructures.IUIParameters)null, States.GeoscapeMain); return false; }
            // As the game does for another base: from a soldier's page it would only go back to the Armory, not open it anew.
            if (ui.StateMachine.IsInState(States.SoldierEditor)) { world.QueueTrigger(Triggers.Hide); }
            world.QueueTrigger(Triggers.MoveTo, fresh, States.Armory);
            return false;
        }

        private static bool StateMachinePrefix(Entity __instance, MethodBase __originalMethod, ref Entity __result)
        {
            if (Scratch > 0 || !OnMirror(__instance.World)) { return true; }
            No(__originalMethod.Name, Other);
            __result = __instance;
            return false;
        }

        /// <summary>Above 0 while a screen works on its own throwaway entity. The firewall stands aside.</summary>
        internal static int Scratch;

        /// <summary>The window waited behind another one, and the host's mission ended meanwhile: it has nothing to show.</summary>
        private static bool _missionOver;

        /// <summary>The mission and the battle map it had before the window opened; the host sends the real one.</summary>
        private static void MapPrefix(object __0, out KeyValuePair<object, object> __state)
        {
            __state = default(KeyValuePair<object, object>);
            _missionOver = false;
            try
            {
                Entity step = (__0 as Xenonauts.Strategy.UI.Parameters.ActivityUIParameters)?.Activity;
                if (step == null || MirrorState.Mode == MirrorMode.Off || (step.World != null && !OnMirror(step.World))) { return; }
                Entity owner = step.World != null && step.IsAlive() ? step.ActivityController()?.Value : null;
                if (owner == null || !owner.IsAlive() || !owner.HasMission()) { _missionOver = true; return; }
                object mission = owner.Mission().value;
                PropertyInfo map = MapOf(mission);
                if (map != null) { __state = new KeyValuePair<object, object>(mission, map.GetValue(mission, null)); }
            }
            catch (Exception ex) { Log.Warn("guest-ui: battle map not kept: " + ex.Message); }
        }

        private static void MapFinalizer(KeyValuePair<object, object> __state)
        {
            if (__state.Key != null) { MapOf(__state.Key).SetValue(__state.Key, __state.Value, null); }
        }

        private static PropertyInfo MapOf(object mission)
        {
            return AccessTools.Property(mission.GetType(), "CachedGCStateConfiguration");
        }

        private static void ScratchPrefix(out bool __state)
        {
            __state = OnMirror(Session.SaveReceiver.MirrorWorld);
            if (__state) { Scratch++; }
        }

        private static void ScratchFinalizer(bool __state) { if (__state) { Scratch--; } }
    }
}
