#if X2COOP_PROBES
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using HarmonyLib;
using Strategy.Systems;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Systems.Objectives;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Systems;
using Xenonauts.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// Probe builds only. Scripted host: map, ground battle, map, using the calls behind the game's
    /// own buttons.
    ///   -x2coop.groundTripMs=ms          start this long after a guest is ready (0 = off)
    ///   -x2coop.groundTripEnd=abort,win  how each battle ends, one trip per word (default abort):
    ///                                    abort, win, lose (all soldiers down), menu (the pause menu's Quit)
    ///   -x2coop.groundTripTurns=n        full turns played before the end, the aliens' too (default 0)
    ///   -x2coop.groundTripMission=name   mission definition (default ambush^tier1)
    ///   -x2coop.groundTripSpeed=0-3      clock speed while the dropship flies (default 1)
    ///   -x2coop.groundTripAlone=1        do not wait for a guest
    ///   -x2coop.groundTripHoldMs=ms      stay in the battle this long before ending it
    ///   -x2coop.groundTripKill=n         soldiers killed: one a turn, the rest before the end
    ///   -x2coop.battleWatch=1            first trip: wait for the watching guest, then play a turn (BattleWatchProbe)
    ///   -x2coop.groundTripStats=1        log soldiers, items and money every 5 s (either role)
    /// </summary>
    internal static class GroundTripProbe
    {
        private static string _step = "wait";
        private static string _seen = "";
        private static float _next, _since, _readyAt, _nextStats, _modalSince, _dialogAt, _nextFlight;
        private static Entity _mission, _ship;
        private static bool _off, _played;
        private static int _trip, _errors, _turn, _killed;
        private static bool _passed;

        /// <summary>MapxProbe: the step now, and two ways to make it wait. Parked: no step runs. HoldAccept: the briefing stays open.</summary>
        internal static string At { get { return _step; } }
        internal static bool Parked, HoldAccept;
        internal static bool Stopped { get { return _off; } }

        internal static void Poll(Runtime.Runner runner)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _next) { return; }
            _next = now + 0.5f;
            if (DebugSettings.GetInt("groundTripStats", 0) != 0 && now >= _nextStats)
            {
                _nextStats = now + 5f;
                try { Stats(); } catch (Exception ex) { Log.Warn("trip stats: " + ex.Message); }
            }
            int ms = DebugSettings.GetInt("groundTripMs", 0);
            if (_off || Parked || ms <= 0 || runner.Transport == null
                || runner.Transport.CurrentRole != NetTransport.Role.Host) { return; }
            try
            {
                Note();
                Step(runner, now, ms);
                _errors = 0;
            }
            catch (Exception ex)
            {
                // Systems can be half built while the screen changes: give up only when it keeps failing.
                _off = ++_errors >= 10;
                Log.Exception("trip step " + _step + (_off ? " (stopped)" : ""), ex);
            }
        }

        private static void Go(string step)
        {
            Log.Info("trip: " + _step + " -> " + step + " after "
                + (int)((Time.realtimeSinceStartup - _since) * 1000f) + "ms");
            _step = step;
            _since = Time.realtimeSinceStartup;
        }

        internal static World Now()
        {
            // XenonautsMain.CurrentWorld stays empty; the screen holds the world.
            var s = XenonautsMain.Instance.ScreenManager.GetCurrentScreen();
            var p = s == null ? null : AccessTools.Property(s.GetType(), "World");
            return p == null ? null : p.GetValue(s, null) as World;
        }

        private static string Ui(World w)
        {
            var ui = w == null ? null : w.GetSystem<StrategyUISystem>();
            return ui == null ? "-" : ui.StateAccessor().ToString();
        }

        internal static string Phase(World w)
        {
            var l = w == null ? null : w.GetSystem<GroundCombatLogicSystem>();
            if (l == null) { return "-"; }
            // Asking throws while the battle world is being built.
            try { return l.GetPhase() + "/" + l.GetStep(); }
            catch { return "?"; }
        }

        private static void Note()
        {
            var sm = XenonautsMain.Instance.ScreenManager;
            World w = Now();
            string s = "screen=" + sm.CurrentScreen + " moving=" + sm.IsTransitioning + " ui=" + Ui(w)
                + " phase=" + Phase(w);
            if (s == _seen) { return; }
            _seen = s;
            Log.Info("trip: " + s);
        }

        private static void Step(Runtime.Runner runner, float now, int ms)
        {
            World w = Now();
            var sm = XenonautsMain.Instance.ScreenManager;
            bool onMap = ScreenGuard.IsOnStrategy && sm.CurrentScreen == GameScreens.Strategy && !sm.IsTransitioning;
            switch (_step)
            {
                case "wait":
                    bool ready = onMap && (DebugSettings.GetInt("groundTripAlone", 0) != 0
                        || (SessionHost.GuestPeerId >= 0 && !MirrorState.HostJoinFreeze
                            && Replication.DeltaSender.PosSent != 0)) && Ships(w).Any(e => e.HasHomeBase());
                    if (!ready) { _readyAt = 0f; return; }
                    if (_readyAt == 0f) { _readyAt = now; }
                    if (now - _readyAt > 60f) { Stop("the map never became free, window " + Ui(w)); return; }
                    if (Talking(w)) { return; }
                    Unblock(w, now);
                    if (Ui(w) != "GeoscapeMain" || now - _readyAt < ms / 1000f) { return; }
                    Fill(w);
                    Create(w);
                    Go("mission");
                    return;
                case "mission":
                    if (now - _since < 1f) { return; }
                    _mission = Nearest(w);
                    if (_mission == null)
                    {
                        if (now - _since > 20f) { Stop("no mission with a map icon"); }
                        return;
                    }
                    if (Talking(w)) { return; }
                    if (!Launch(w))
                    {
                        // After a battle the ship refuels and rearms, which needs the clock.
                        if (now - _since > 180f) { Stop("no dropship can launch"); }
                        Unblock(w, now);
                        Run(w);
                        _next = now + 3f;
                        return;
                    }
                    Go("fly");
                    return;
                case "fly":
                    if (Ui(w) == "LaunchGCMission")
                    {
                        Component e = Find("Xenonauts.Strategy.UI.LaunchGCMissionElement");
                        if (_dialogAt == 0f) { _dialogAt = now; }
                        if (e == null || now - _dialogAt < 3f) { return; }
                        _dialogAt = 0f;
                        Click(e, "startButton");
                        Go("loading");
                        return;
                    }
                    // A conversation pauses the clock and holds back every queued window, the launch window too.
                    if (now >= _nextFlight) { _nextFlight = now + 2f; Flight(w); }
                    if (Talking(w)) { return; }
                    Unblock(w, now);
                    if (Ui(w) == "GeoscapeMain" && w.GetSystem<TimeTransitionSystem>().IsPaused()) { Run(w); }
                    if (w.GetSystem<StrategyLogicSystem>().StateAccessor() == StrategyStates.GameOver) { Stop("the campaign ended"); return; }
                    if (!_mission.IsAlive() || !_mission.HasMission()) { Stop("the mission ended before the dropship arrived"); return; }
                    if (now - _since > 240f) { Stop("the dropship never arrived"); }
                    return;
                case "loading":
                    if (sm.CurrentScreen != GameScreens.GroundCombat || Phase(w) == "-" || Phase(w) == "?") { Accept(); return; }
                    if (PhotoProbe.On && PhotoProbe.ReadOn(w)) { return; } // a mission may open with a conversation
                    if (!w.GetSystem<GroundCombatLogicSystem>().IsInPhase(GCPhases.DEPLOY_CONTROL)
                        && !w.GetSystem<GroundCombatLogicSystem>().IsInPhase(GCPhases.TURN_CONTROL)) { Accept(); return; }
                    Go("deploy");
                    return;
                case "deploy":
                    Accept();
                    if (_trip == 0 && Battle.BattleWatch.GuestPending && now - _since < 90f) { return; }
                    var logic = w.GetSystem<GroundCombatLogicSystem>();
                    if (logic.IsInPhase(GCPhases.DEPLOY_CONTROL)
                        && Traverse.Create(w.GetSystem<GroundCombatUIStateSystem>()).Field("_deployPromise").GetValue() != null)
                    {
                        w.GetSystem<GroundCombatUIStateSystem>().PlayerPassDeployment();
                        return;
                    }
                    if (PhotoProbe.On && PhotoProbe.ReadOn(w)) { return; }
                    if (logic.IsInPhase(GCPhases.TURN_CONTROL)
                        && w.GetSystem<GroundCombatUIStateSystem>().CanEndTurn(w, Me(w))) { Go("battle"); }
                    return;
                case "battle":
                    if (onMap || (sm.CurrentScreen == GameScreens.GroundCombat && Over(w))) { Go("ending"); return; }
                    Accept();
                    if (_trip == 0 && Battle.BattleWatch.Enabled && !_played)
                    {
                        _next = now + 0.25f;
                        _played = PhotoProbe.On ? Photo(w) : BattleWatchProbe.TurnScript(w, Me(w));
                        _since = now;
                        return;
                    }
                    if (now - _since < DebugSettings.GetInt("groundTripHoldMs", 3000) / 1000f) { return; }
                    if (_turn < DebugSettings.GetInt("groundTripTurns", 0))
                    {
                        if (now - _since > 420f) { Stop("the turns take too long, turn " + _turn); return; }
                        Turn(w);
                        return;
                    }
                    if (!w.GetSystem<GroundCombatUIStateSystem>().CanEndTurn(w, Me(w))) { return; }
                    Log.Info("trip: before the end " + Count(w));
                    if (Ends()[_trip] == "menu")
                    {
                        Log.Info("trip: quit to the main menu, accepted=" + sm.RequestMoveTo(GameScreens.MainMenu, null, true));
                        Go("menu");
                        return;
                    }
                    End(w);
                    Go("ending");
                    return;
                case "menu":
                    if (sm.IsTransitioning || sm.CurrentScreen != GameScreens.MainMenu || now - _since < 12f) { return; }
                    _off = true;
                    Log.Info("trip: at the main menu, guest=" + SessionHost.HasGuest + " session=" + runner.SessionId
                        + " role=" + runner.Transport.CurrentRole);
                    return;
                case "ending":
                    if (onMap) { Go("results"); return; }
                    if (now - _since > 240f) { Stop("the battle did not end"); }
                    return;
                case "results":
                    if (Ui(w) == "GroundMissionResultAll")
                    {
                        Component e = Find("Xenonauts.Strategy.UI.GroundMissionResultAllElement");
                        if (e == null || now - _since < 3f) { return; }
                        Stats();
                        Click(e, "okButton");
                        Go("closing");
                        return;
                    }
                    if (now - _since > 90f) { Stop("no results window"); }
                    return;
                case "closing":
                    if (now - _since < 3f || Talking(w)) { return; }
                    Unblock(w, now);
                    if (Ui(w) != "GeoscapeMain" && now - _since < 40f) { return; }
                    Stats();
                    Go("done");
                    _turn = _killed = 0;
                    _passed = false;
                    if (++_trip < Ends().Length) { _readyAt = 0f; Go("wait"); }
                    else { _off = true; }
                    Replication.WorldHash.RequestNow(runner, "trip");
                    return;
            }
        }

        private static IEnumerator<bool> _photo;

        private static bool Photo(World w)
        {
            if (PhotoProbe.ReadOn(w)) { return false; }
            if (_photo == null) { _photo = PhotoProbe.HostScene(w, Me(w)).GetEnumerator(); }
            return !_photo.MoveNext();
        }

        private static void Stop(string why)
        {
            _off = true;
            Log.Warn("trip: stopped at " + _step + ": " + why);
        }

        internal static Entity Me(World w)
        {
            return w.GetPlayer(XenonautsConstants.Players.XENONAUT);
        }

        private static Entity Icon() { return IconOf(_mission); }

        private static Entity IconOf(Entity mission)
        {
            return mission.Mission().TryGetActivity(StrategyConstants.ACTIVITY_KEY_GEOSCAPE_ICON).GetOrDefault();
        }

        private static Entity Nearest(World w)
        {
            Entity ship = Ships(w).FirstOrDefault(e => e.HasHomeBase()), best = null;
            float least = float.MaxValue;
            foreach (Entity m in w.GetSystem<MissionSystem>().GetMissions())
            {
                if (!m.HasMission() || !m.Mission().Is<IMissionWithCreateGCMissionContext>()) { continue; }
                Entity icon = IconOf(m);
                if (icon == null || !icon.HasPosition()) { continue; }
                // In the hangar the ship itself is not at its place on the map; its base is.
                Entity home = ship.HomeBase().Value;
                float d = Vector3.Distance((home.HasPosition() ? home : ship).Position().value, icon.Position().value);
                string tag = Convert.ToString(Traverse.Create(m.Mission().GetRawDefinition()).Property("Tag").GetValue());
                Log.Info("trip: mission e=" + m.ID + " " + m.Mission().GetRawDefinition().GetType().Name
                    + " name=" + (m.HasName() ? m.Name().value : "?") + " tag=" + tag + " distance=" + d.ToString("0.0")
                    + " time=" + (icon.HasDuration() ? icon.Duration().ToString() : "-"));
                // Losing the opening mission at ATLAS Base ends the campaign (game_overs/atlas_reclaim^defeat).
                if (tag.Contains("atlas_base") && Ends()[_trip] != "win") { continue; }
                if (d < least) { least = d; best = m; }
            }
            return best;
        }

        private static void Flight(World w)
        {
            Entity team = _ship.HasSquadron() ? _ship.Squadron().Value : null, icon = _mission.IsAlive() && _mission.HasMission() ? Icon() : null;
            Log.Info("trip: flight ship=" + _ship.AircraftStateMachine().State + " team=" + (team == null ? "none" : "e" + team.ID)
                + " left=" + (team == null || icon == null || !team.HasPosition() || !icon.HasPosition() ? "?"
                    : Vector3.Distance(team.Position().value, icon.Position().value).ToString("0.0"))
                + " paused=" + w.GetSystem<TimeTransitionSystem>().IsPaused() + " windows waiting=" + Waiting(w));
        }

        /// <summary>Windows the game has yet to open.</summary>
        internal static int Waiting(World w)
        {
            var stack = Traverse.Create(w.GetSystem<StrategyUISystem>()).Field("_triggerQueueStack").GetValue() as IEnumerable;
            return stack == null ? -1 : stack.Cast<ICollection>().Sum(l => l.Count);
        }

        private static void Run(World w)
        {
            w.QueueEvent(TimeControlCommand.Resume(true));
            w.QueueEvent(TimeControlCommand.SetSpeedTo(DebugSettings.GetInt("groundTripSpeed", 1)));
        }

        /// <summary>Ends a waiting conversation or story text as its skip button does. True while one was open.</summary>
        internal static bool Talking(World w)
        {
            foreach (object el in w.GetSystem<Xenonauts.Common.UI.Systems.CharacterDialogueSystem>().GetElements())
            {
                var d = el as global::Common.UI.Elements.CharacterDialogueElement;
                // The panel can stay visible after its story ended, so it does not count as open.
                if (d == null || !d.IsVisible) { continue; }
                AccessTools.Method(typeof(global::Common.UI.Elements.CharacterDialogueElement), "SkipCharacterDialogue").Invoke(d, null);
            }
            var ink = w.GetSystem<global::Common.Ink.InkSystem>();
            if (ink == null || Traverse.Create(ink).Field("_activeStory").GetValue() == null) { return false; }
            Log.Info("trip: end a story, holding windows back=" + ink.IsHandlingUIBlockingStory + " waiting=" + Waiting(w));
            AccessTools.Method(typeof(global::Common.Ink.InkSystem), "EndStory").Invoke(ink, null);
            return true;
        }

        private static void Create(World w)
        {
            string name = DebugSettings.Get("groundTripMission") ?? "ambush^tier1";
            var def = StrategyConstants.MISSION_DEFINITIONS.Find(name);
            if (PhotoProbe.On) { Log.Info("trip: missions of the game: " + Names()); }
            Log.Info("trip: mission " + name + " found=" + (def != null && def.Exists()));
            w.QueueEvent(new CreateMissionRequest { DefinitionRef = def, AutoStart = true });
        }

        private static string Names()
        {
            try { return string.Join(" ", StrategyConstants.MISSION_DEFINITIONS.FileNames.Select(k => k.ToString()).ToArray()); }
            catch (Exception ex) { return StrategyConstants.MISSION_DEFINITIONS.GetType() + " " + ex.Message; }
        }

        // A new campaign has no base (and so no usable dropship) until one is built: use buildBaseMs.
        internal static void Fill(World w)
        {
            var teams = w.GetSystem<StrikeTeamSystem>();
            foreach (Entity ship in Ships(w))
            {
                Entity home = ship.HasHomeBase() ? ship.HomeBase().Value : null;
                if (home == null) { continue; }
                var men = teams.GetAvailableActorsForStrikeTeamsAtGeoBase(home, new List<Entity> { ship }, true, true)
                    .Where(a => a.HasRank() && !a.HasAssignedStrikeTeamSlot()).ToList();
                var slots = StrikeTeamSystem.GetEmptyStrikeTeamSlots(ship).ToList();
                int n = Math.Min(men.Count, slots.Count);
                for (int i = 0; i < n; i++)
                {
                    AccessTools.Method(typeof(StrikeTeamSystem), "AssignActorToStrikeTeamSlot").Invoke(teams, new object[] {
                        men[i], slots[i], home, Traverse.Create(typeof(Xenonauts.Common.Components.Item.MainBaseSlots))
                            .Method("Stores").GetValue(), true, true });
                }
                Log.Info("trip: ship e=" + ship.ID + " free soldiers=" + men.Count + " empty seats=" + slots.Count
                    + " crew=" + StrikeTeamSystem.GetMembersOfStrikeTeam(ship).Count());
            }
        }

        private static List<Entity> Ships(World w)
        {
            return w.FindAllEntitiesMatching(Matcher.All<Xenonauts.Strategy.Components.AircraftStateMachineComponent>())
                .Where(e => e.HasDropshipIdentifier()).ToList();
        }

        private static bool Launch(World w)
        {
            var ships = Ships(w);
            Log.Info("trip: dropships=" + ships.Count + " missions="
                + w.GetSystem<MissionSystem>().GetMissions().Count());
            foreach (Entity ship in ships)
            {
                var squad = new[] { ship };
                var can = AlienGroundMission.OnCanLaunch(squad, Icon());
                Log.Info("trip: ship e=" + ship.ID + " crew=" + StrikeTeamSystem.GetMembersOfStrikeTeam(ship).Count()
                    + " can=" + can.Succeeded + " " + can.FormattedMessages);
                if (can.Failed) { continue; }
                _ship = ship;
                AlienGroundMission.OnLaunch(squad, Icon());
                Run(w);
                return true;
            }
            return false;
        }

        private static string[] Ends()
        {
            return (DebugSettings.Get("groundTripEnd") ?? "abort").Split(',');
        }

        private static bool Over(World w)
        {
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            return logic.IsInPhase(GCPhases.GAME_END) || logic.IsInPhase(GCPhases.TERMINAL);
        }

        // One full round: end our turn, then wait until it is our turn again.
        private static void Turn(World w)
        {
            var ui = w.GetSystem<GroundCombatUIStateSystem>();
            if (_passed)
            {
                if (!w.GetSystem<GroundCombatLogicSystem>().IsInPhase(GCPhases.TURN_CONTROL) || !ui.CanEndTurn(w, Me(w))) { return; }
                _passed = false;
                _turn++;
                Log.Info("trip: turn " + _turn + " over " + Count(w));
                if (_killed < DebugSettings.GetInt("groundTripKill", 0)) { Kill(w, 1); }
                return;
            }
            _passed = ui.TryEndTurn(w, Me(w));
            if (_passed) { _next = Time.realtimeSinceStartup + 2f; } // our own turn has to close first
        }

        private static string Count(World w)
        {
            var men = Units(Me(w)).ToList();
            return "soldiers=" + men.Count + " hp=" + men.Sum(e => e.HasHitPoints() ? e.HitPoints().Value : 0f).ToString("0")
                + " aliens=" + Units(w.GetPlayer(XenonautsConstants.Players.ALIEN)).Count();
        }

        private static void Kill(World w, int n)
        {
            foreach (Entity e in Units(Me(w)).Take(n))
            {
                _killed++;
                e.HitPointsToMinimum();
                Log.Info("trip: soldier e=" + e.ID + " put at minimum hit points");
            }
        }

        private static void End(World w)
        {
            string end = Ends()[_trip];
            Kill(w, end == "lose" ? 99 : DebugSettings.GetInt("groundTripKill", 0) - _killed);
            if (end == "lose")
            {
                Log.Info("trip: all soldiers down, end turn=" + w.GetSystem<GroundCombatUIStateSystem>().TryEndTurn(w, Me(w)));
                return;
            }
            if (end != "win")
            {
                w.QueueEvent(new AbortMissionObjectiveCommand(Me(w)));
                return;
            }
            var aliens = Units(w.GetPlayer(XenonautsConstants.Players.ALIEN)).ToList();
            foreach (Entity e in aliens) { e.HitPointsToMinimum(); }
            Log.Info("trip: aliens put at minimum hit points=" + aliens.Count + " end turn="
                + w.GetSystem<GroundCombatUIStateSystem>().TryEndTurn(w, Me(w)));
        }

        private static IEnumerable<Entity> Units(Entity player)
        {
            var all = player == null ? null : player.Controlling();
            return all == null ? new List<Entity>()
                : ((IEnumerable)all).Cast<Entity>().Where(e => e.HasLifeStatus() && e.LifeStatus().IsConscious()).ToList();
        }

        // Closes a window that would keep the clock paused while the dropship flies.
        private static void Unblock(World w, float now)
        {
            string s = Ui(w);
            if (s == "GeoscapeMain" || s == "-") { _modalSince = 0f; return; }
            if (_modalSince == 0f) { _modalSince = now; return; }
            if (now - _modalSince < 3f) { return; }
            _modalSince = 0f;
            foreach (MonoBehaviour b in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (!b.isActiveAndEnabled || !IsModal(b.GetType())) { continue; }
                Log.Info("trip: close " + b.GetType().Name + " in " + s);
                AccessTools.Method(b.GetType(), "DiscardAndDismiss").Invoke(b, null);
                // The intro window ignores being dismissed: its button leads on to placing the first base.
                if (s == "StrategyIntro") { break; }
                w.QueueEvent(TimeControlCommand.Resume(true));
                return;
            }
            Log.Info("trip: hide " + s);
            w.QueueTrigger(StrategyUITriggers.Hide);
            w.QueueEvent(TimeControlCommand.Resume(true));
        }

        private static bool IsModal(Type t)
        {
            for (; t != null; t = t.BaseType)
            {
                if (t.Name == "StrategyModalElement`1") { return true; }
            }
            return false;
        }

        /// <summary>The loading screen waits for a click on its button.</summary>
        internal static bool Briefing
        {
            get
            {
                Component e = Find("Xenonauts.Screens.LoadingScreen.LoadingScreenBehavior");
                if (e == null || Traverse.Create(e).Field("_promise").GetValue() == null) { return false; }
                object button = Traverse.Create(e).Field("acceptButton").GetValue();
                return (bool)AccessTools.Property(button.GetType(), "interactable").GetValue(button, null);
            }
        }

        internal static void Accept()
        {
            Component brief = Find("Xenonauts.GroundCombat.UI.Elements.GCMissionBriefingElement");
            if (brief != null && ((MonoBehaviour)brief).isActiveAndEnabled)
            {
                Log.Info("trip: close the briefing in the battle");
                AccessTools.Method(brief.GetType(), "DiscardAndDismiss").Invoke(brief, null);
                return;
            }
            if (HoldAccept || !Briefing) { return; }
            Log.Info("trip: accept the briefing");
            Click(Find("Xenonauts.Screens.LoadingScreen.LoadingScreenBehavior"), "acceptButton");
        }

        private static Component Find(string type)
        {
            return UnityEngine.Object.FindObjectOfType(AccessTools.TypeByName(type)) as Component;
        }

        private static void Click(Component e, string field)
        {
            object b = Traverse.Create(e).Field(field).GetValue();
            object ev = Traverse.Create(b).Field("onLeftClick").GetValue();
            Log.Info("trip: click " + e.GetType().Name + "." + field);
            // UnityEventBase also has a non-public Invoke(object[]), so pick the public one. Handlers sit on
            // onLeftClick for most buttons and on onClick for the results window: raise both.
            if (ev != null)
            {
                ev.GetType().GetMethods().First(m => m.Name == "Invoke" && m.GetParameters().Length == 1)
                    .Invoke(ev, new object[] { null });
            }
            object click = AccessTools.Property(b.GetType(), "onClick").GetValue(b, null);
            click.GetType().GetMethods().First(m => m.Name == "Invoke" && m.GetParameters().Length == 0)
                .Invoke(click, null);
        }

        private static void Stats()
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null || !ScreenGuard.IsOnStrategy) { return; }
            Entity me = Me(w);
            var men = new SortedDictionary<string, int>();
            float hp = 0f;
            foreach (Entity e in w.FindAllEntitiesMatching(
                Matcher.All<Common.Components.GuidComponent>()))
            {
                if (!e.HasRank() || !e.HasHitPoints()) { continue; }
                string k = e.HasActorAssignmentStateMachine() ? e.ActorAssignmentStateMachine().State.ToString() : "none";
                int n;
                men.TryGetValue(k, out n);
                men[k] = n + 1;
                hp += e.HitPoints().Value;
            }
            int items = 0;
            float qty = 0f;
            foreach (Entity e in w.FindAllEntitiesMatching(Matcher.All<Common.Components.GuidComponent>()))
            {
                if (!e.HasQuantity()) { continue; }
                items++;
                qty += e.Quantity().Value;
            }
            Log.Info("trip stats: cash=" + (me != null && me.HasCash() ? me.Cash().Value.ToString("0") : "?")
                + " men=" + string.Join(",", men.Select(p => p.Key + ":" + p.Value).ToArray()) + " hp=" + hp.ToString("0")
                + " stacks=" + items + " qty=" + qty.ToString("0") + " missions="
                + w.GetSystem<MissionSystem>().GetMissions().Count() + " ui=" + Ui(w)
                + " banner=" + UI.CoopPanel.Phase);
            foreach (Entity m in w.FindAllEntitiesMatching(Matcher.All<Xenonauts.Strategy.Components.MissionComponent>()))
            {
                string kept = MapName(m.Mission().value);
                if (kept == null) { continue; }
                // What the mission window does when it opens; on the guest it must not change anything.
                ((IMissionWithCreateGCMissionContext)m.Mission().value).GetGroundMissionInformationData();
                Log.Info("trip map: mission e=" + m.ID + " kept=" + kept + " window=" + MapName(m.Mission().value));
            }
        }

        private static string MapName(object mission)
        {
            var p = mission == null ? null : AccessTools.Property(mission.GetType(), "CachedGCStateConfiguration");
            object kept = p == null ? null : p.GetValue(mission, null);
            if (kept == null || !(bool)Traverse.Create(kept).Field("IsSet").GetValue()) { return null; }
            var c = (Xenonauts.GroundCombat.GCStateConfiguration)Traverse.Create(kept).Field("Value").Field("Item1").GetValue();
            return !c.IsResolved || c.IsDirty ? "unresolved" : c.ResolvedMap.ToString();
        }
    }
}
#endif
