#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Core.Utils;
using Artitas.Utils;
using Common.Ink;
using HarmonyLib;
using UnityEngine;
using X2Coop.Runtime;
using Xenonauts.AirCombat;
using Xenonauts.AirCombat.Core;
using Xenonauts.AirCombat.Mechanics;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Systems;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using Players = Xenonauts.XenonautsConstants.Players;

namespace X2Coop.AirWatch
{
    /// <summary>
    /// Test only. -x2coop.airCombat=fight,lose,auto makes the host run those air combats one after
    /// another once a guest is ready (-x2coop.airCombatSolo=1: without a guest):
    ///   fight  played out, then every UFO is destroyed     lose  the same for the interceptors
    ///   auto   the game's own auto-resolve                 fly   nobody is destroyed, runs until
    ///                                                            the game ends it or 60 s pass
    /// -x2coop.airCombatMs=start delay, -x2coop.airCombatFightMs=length of the fight.
    /// -x2coop.airCombatHome=1 uses the campaign's own interceptors, launched from their base.
    /// -x2coop.airCombatFlip=1 unticks the host's box "Let the guest watch air combat" three seconds
    /// into each fight and ticks it again three seconds later.
    /// Both sides log their state every two seconds. The guest closes popups that hide the picture.
    /// </summary>
    internal static class AirCombatProbe
    {
        private enum Stage { Idle, Launching, Starting, Fighting, Ending, Results, Settling, Done }

        private static Stage _stage;
        private static int _next;
        private static float _at, _report, _giveUp, _flipAt;
        private static string _kind;
        private static bool _hit, _shown;
        private static int _tries, _flips;
        private static List<Entity> _combatants;

        internal static void Tick(Runner runner, float now)
        {
            string plan = DebugSettings.Get("airCombat");
            if (string.IsNullOrEmpty(plan) || runner == null || runner.Transport == null) { return; }
            try
            {
                bool host = runner.Transport.CurrentRole == Net.NetTransport.Role.Host;
                World w = host ? Session.ScreenGuard.StrategyWorld : Session.SaveReceiver.MirrorWorld;
                // The campaign loads a while after its world appears.
                if (w == null || w.FindTagged<Xenonauts.Strategy.Components.MainBase.GeoscapeClockTag>() == null
                    || w.GetPlayer(Players.ALIEN) == null) { _at = 0f; return; }
                if (now >= _report && (host || Mirror.MirrorState.Active))
                {
                    _report = now + 2f;
                    try { Log.Info("air-probe: " + (host ? "host " + _stage : "guest") + " " + Describe(w) + (host ? "" : Seen(runner, now))); }
                    catch (Exception ex) { Log.Exception("air-probe describe", ex); }
                    if (!host && AirCombatLink.GuestPicture(runner) != null && Session.MapClock.Shows(w, StrategyUIStates.Modal))
                    {
                        Log.Info("air-probe: guest closes a popup");
                        w.HandleTrigger(StrategyUITriggers.Hide);
                    }
                }
                if (host) { Drive(runner, w, plan.Split(','), now); }
            }
            catch (Exception ex) { Log.Exception("air-probe " + _stage, ex); _stage = Stage.Done; }
        }

        private static string Seen(Runner runner, float now)
        {
            string s = " | banner=" + UI.CoopPanel.Phase + " text=" + (AirCombatLink.GuestText(runner) ?? "-");
            AirPicture p = AirCombatLink.GuestPicture(runner);
            if (p == null) { return s; }
            p.Step(now);
            return s + " onMap=" + AirCombatView.OnMap() + " frames=" + p.Frames + " speed=" + p.Speed + " shots=" + p.Shots.Length + " [" + string.Join(" ", p.Planes.Select(a =>
                a.Id + "@" + a.X.ToString("0") + "," + a.Z.ToString("0") + ":" + a.HitPoints + "/" + a.State).ToArray()) + "]";
        }

        /// <summary>The game's nested activity steps rely on delayed mutations, which are only on while the world runs.</summary>
        private static void Inside(World w, Action action)
        {
            AccessTools.Method(typeof(World), "PushMutationDelayStack").Invoke(w, null);
            try { action(); }
            finally { AccessTools.Method(typeof(World), "PopAndHandleMutationDelayStack").Invoke(w, null); }
        }

        /// <summary>
        /// A hidden host never works through its dialog queue (popups wait behind each other for the
        /// player), so do it here: close what is open and pull the next one until the wanted one is up.
        /// </summary>
        private static void Drain(World w, StrategyUIStates want)
        {
            var ui = w.GetSystem<StrategyUISystem>();
            for (int i = 0; i < 8 && ui.StateMachine.State != want; i++)
            {
                if (ui.StateMachine.State != StrategyUIStates.GeoscapeMain) { w.HandleTrigger(StrategyUITriggers.Hide); }
                AccessTools.Method(typeof(StrategyUISystem), "ProcessTriggerQueueStack").Invoke(ui, null);
            }
            Log.Info("air-probe: drained dialogs, ui=" + ui.StateMachine.State + " wanted=" + want);
        }

        private static void Flip(float now)
        {
            if (_flips >= 2 || now < _flipAt || DebugSettings.GetInt("airCombatFlip", 0) == 0) { return; }
            _flipAt = now + 3f;
            AirCombatLink.Allow(_flips++ == 1);
        }

        private static void StartDirectly(World w)
        {
            Entity act = w.FindAllEntitiesMatching(Matcher.All<ActivityStateMachineComponent, ActivityControllerLink>())
                .First(a => a.HasName() && a.Name().value == "Execute" && a.ActivityController().Value.HasMission());
            Log.Info("air-probe: starting combat without its dialog");
            w.HandleEvent(new StartAirCombatCommand { Parameters = new ACParameters { Activity = act, Simulate = _kind == "auto" } });
        }

        private static object Driver(World w)
        {
            return AccessTools.Field(typeof(AirCombatDriverSystem), "_acDriver").GetValue(w.GetSystem<AirCombatDriverSystem>());
        }

        private static World CombatWorld(World w)
        {
            object d = Driver(w);
            return d is AirCombatController ? (World)AccessTools.Field(typeof(AirCombatController), "_acWorld").GetValue(d) : null;
        }

        private static bool CanvasOn(StrategyUISystem ui)
        {
            var go = (GameObject)AccessTools.Field(ui.GetType(), "canvasGO").GetValue(ui);
            return go != null && go.activeInHierarchy;
        }

        private static string Describe(World w)
        {
            Entity clock = w.FindTagged<Xenonauts.Strategy.Components.MainBase.GeoscapeClockTag>();
            object d = Driver(w);
            var ui = w.GetSystem<StrategyUISystem>();
            int missions = w.FindAllEntitiesMatching(Matcher.All<MissionComponent>()).Count(m => m.Mission().Is<AirCombatMission>());
            string s = "clock=" + clock.GeoscapeDateTime().value.ToString("MM-dd HH:mm")
                + " paused=" + w.GetSystem<TimeTransitionSystem>().IsPaused()
                + " ui=" + ui.StateMachine.State + " canvas=" + CanvasOn(ui)
                + " driver=" + (d == null ? "-" : d.GetType().Name) + " airMissions=" + missions
                + " acts=[" + string.Join(" ", w.FindAllEntitiesMatching(Matcher.All<ActivityStateMachineComponent, ActivityControllerLink>())
                    .Where(a => { Entity c = a.ActivityController().Value; return c != null && c.HasMission() && c.Mission().Is<AirCombatMission>(); })
                    .Select(a => (a.HasName() ? a.Name().value : "?") + ":" + a.ActivityStateMachine().State).ToArray()) + "]"
                + " aircraft=[" + string.Join(" ", w.FindGroup<AircraftGroup>().Where(a => a.HasHitPoints()).Select(a =>
                    a.ID + ":" + a.HitPoints().Value.ToString("0") + "/" + a.HitPoints().Maximum.ToString("0")).ToArray()) + "]";
            World ac = CombatWorld(w);
            if (ac == null) { return s; }
            return s + " | ac state=" + ac.GetSystem<ACLogicSystem>().StateMachine.State + " speed=" + ac.GetSystem<ACLogicSystem>().Speed
                + " shots=" + ac.FindGroup<AirCombatProjectileGroup>().Count
                + " [" + string.Join(" ", ac.FindGroup<AircraftGroup>().Select(a => a.ID + "@"
                    + a.Transformation().position.x.ToString("0") + "," + a.Transformation().position.z.ToString("0")
                    + ":" + a.HitPoints().Value.ToString("0") + "/" + a.AirCombatDamageableLifecycleState().value).ToArray()) + "]";
        }

        private static void Go(Stage s, float now, float wait) { _stage = s; _at = now + wait; Log.Info("air-probe: -> " + s); }

        private static void Drive(Runner runner, World w, string[] plan, float now)
        {
            bool solo = DebugSettings.GetInt("airCombatSolo", 0) != 0;
            if (_stage == Stage.Idle)
            {
                if (_next >= plan.Length) { Go(Stage.Done, now, 0f); return; }
                if (!solo && (Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze
                    || Replication.DeltaSender.PosSent == 0)) { _at = 0f; return; }
                if (_at == 0f) { _at = now + DebugSettings.GetInt("airCombatMs", 8000) / 1000f; }
                if (now < _at) { return; }
                _kind = plan[_next++];
                _hit = false;
                Spawn(w);
                Go(Stage.Launching, now, 3f);
                return;
            }
            if (_stage == Stage.Fighting) { Flip(now); }
            if (_stage == Stage.Done || now < _at) { return; }
            World ac = CombatWorld(w);
            if (_stage == Stage.Launching)
            {
                Inside(w, () => AirCombatMission.Create(w, Optional.None, _combatants, AirCombatConstants.MAP_DEFAULT, Optional.None, 0,
                    Optional.None, _kind == "auto", false, null, null, null, null, null));
                _giveUp = now + 25f;
                _tries = 0;
                _shown = false;
                Log.Info("air-probe: mission created kind=" + _kind);
                Go(Stage.Starting, now, 0f);
            }
            else if (_stage == Stage.Starting)
            {
                if (Driver(w) == null && now > _giveUp - 22f && _tries < 2)
                {
                    if (_tries++ == 0) { Drain(w, StrategyUIStates.AirCombat); } else { StartDirectly(w); }
                    Go(Stage.Starting, now, 2f);
                    return;
                }
                if (now > _giveUp) { Log.Info("air-probe: FAILED, no combat opened"); _stage = Stage.Done; return; }
                if (_kind == "auto") { if (Driver(w) != null) { Go(Stage.Ending, now, 0f); } return; }
                if (ac == null || !ac.GetSystem<ACLogicSystem>().StateMachine.IsInState(ACStates.Deploy)) { return; }
                ac.HandleEvent(new ACChangeSpeedCommand(ACChangeSpeedCommand.Options.SpecifiedSpeed, 2));
                _flipAt = now + 3f;
                _flips = 0;
                Go(Stage.Fighting, now, DebugSettings.GetInt("airCombatFightMs", 10000) / 1000f);
            }
            else if (_stage == Stage.Fighting)
            {
                if (ac == null) { Go(Stage.Ending, now, 0f); return; }
                if (!ac.GetSystem<ACLogicSystem>().StateMachine.IsInState(ACStates.Combat)) { Go(Stage.Ending, now, 0f); return; }
                if (_kind == "fly") { if (now < _at + 60f) { return; } }
                if (_hit) { return; }
                _hit = true;
                Entity side = ac.GetPlayer(_kind == "lose" ? Players.XENONAUT : Players.ALIEN);
                foreach (Entity a in ac.FindGroup<AircraftGroup>().ToList())
                {
                    if (a.Owner().Value == side) { ACDamageSystem.SelfDestruct(a, AirCombatDamageHistoryComponent.Tag.SelfDestruct); }
                }
                Log.Info("air-probe: destroyed side " + (_kind == "lose" ? "interceptors" : "ufos"));
            }
            else if (_stage == Stage.Ending)
            {
                if (Driver(w) == null) { Go(Stage.Results, now, 4f); }
            }
            else if (_stage == Stage.Results)
            {
                var ui = w.GetSystem<StrategyUISystem>();
                if (!_shown)
                {
                    _shown = true;
                    if (ui.StateMachine.State != StrategyUIStates.AirMissionResult) { Drain(w, StrategyUIStates.AirMissionResult); }
                    _at = now + 4f; // leave it up like a player reading it
                    return;
                }
                Log.Info("air-probe: result screen ui=" + ui.StateMachine.State);
                w.QueueTrigger(StrategyUITriggers.Hide);
                Go(Stage.Settling, now, 6f);
            }
            else if (_stage == Stage.Settling)
            {
                if (Session.SessionHost.GuestPeerId >= 0 && !Mirror.MirrorState.HostJoinFreeze) { Replication.WorldHash.RequestNow(runner, "air-probe " + _kind); }
                _stage = Stage.Idle;
                _at = 0f;
            }
        }

        private static void Spawn(World w)
        {
            Entity us = w.GetPlayer(Players.XENONAUT);
            Entity them = w.GetPlayer(Players.ALIEN);
            List<Entity> squadrons = AirCombatConstants.PLAYER_SPAWN_TABLE_DEFAULT.Get().Produce(w, us, false, Optional.None, Optional.None);
            _combatants = squadrons.SelectMany(q => q.SquadronMembers()).ToList();
            Log.Info("air-probe: spawned " + string.Join(" ", _combatants.Select(a =>
                a.ID + "=" + (a.HasName() ? a.Name().value : "?") + (a.Owner().Value == them ? "(ufo)" : "(xen)")).ToArray()));
            if (DebugSettings.GetInt("airCombatHome", 0) == 0) { return; }
            List<Entity> home = w.GetSystem<XenonautAircraftSystem>().GetXenonautAircraft()
                .Where(a => a.HasHomeBase() && !_combatants.Contains(a) && !a.HasSquadron() && a.HasAirCombatFuel()).Take(2).ToList();
            Entity ufo = _combatants.First(a => a.Owner().Value == them);
            Common.DataStructures.Result ok = w.GetSystem<XenonautSquadronSystem>().CanCreateSquadronAndLaunch(home, ufo);
            Log.Info("air-probe: home interceptors " + home.Count + " launch " + (ok.Failed ? "refused" : "ok"));
            if (home.Count == 0 || ok.Failed) { return; }
            w.GetSystem<XenonautSquadronSystem>().CreateSquadronAndLaunch(home, ufo);
            _combatants = _combatants.Where(a => a.Owner().Value == them).Concat(home).ToList();
        }
    }
}
#endif
