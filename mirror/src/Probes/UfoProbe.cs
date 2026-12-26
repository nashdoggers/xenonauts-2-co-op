#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Artitas;
using Artitas.Utils;
using Common.Content;
using Common.FSM.Events;
using Strategy.Systems;
using UnityEngine;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Probes
{
    /// <summary>
    /// World map script for a hidden host + guest run: -x2coop.ufo=&lt;ms&gt; on both.
    /// The host waits for a ready guest plus that long, then builds a base, spawns a scout
    /// through MissionSystem, has it detected, sends an interceptor after it and calls it
    /// home, shoots the scout down the way AirCombatMission does, and lets the crash site
    /// run out. Both sides log everything on the map (cities left out) as "ufo: map" lines.
    /// Knobs: ufoDef (mission definition file), ufoSpeed (clock speed while things fly, 0-3),
    /// ufoNoIntercept=1.
    /// </summary>
    internal static class UfoProbe
    {
        private static float _t0, _nextLog, _next;
        private static int _step;
        private static int _speed = -1;
        private static Entity _ufo, _wing;
        private static string _lastMap;

        public static void Tick(NetTransport t)
        {
            int ms = DebugSettings.GetInt("ufo", 0);
            if (ms <= 0 || t == null) { return; }
            bool host = t.CurrentRole == NetTransport.Role.Host;
            World w = host ? Session.ScreenGuard.StrategyWorld : Session.SaveReceiver.MirrorWorld;
            if (w == null || w.Disposed) { return; }
            if (host && DebugSettings.GetInt("twoBases", 0) > 0 && Bases(w).Count() < 2) { return; } // SecondBaseProbe is still busy
            float now = Time.realtimeSinceStartup;
            try
            {
                if (now >= _nextLog)
                {
                    _nextLog = now + 0.25f;
                    LogMap(w, host);
                    if (host && _t0 > 0f) { KeepClockRunning(w, _speed); }
                }
                if (!host) { return; }
                if (Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze
                    || Replication.DeltaSender.PosSent == 0) { return; }
                if (_t0 == 0f) { _t0 = now; _next = now + ms / 1000f; }
                if (now >= _next) { Step(w, now); }
            }
            catch (Exception ex)
            {
                Log.Exception("ufo probe step=" + _step, ex);
                _step++;
                _next = now + 2f;
            }
        }

        private static void Step(World w, float now)
        {
            var squads = w.GetSystem<XenonautSquadronSystem>();
            switch (_step)
            {
                case 0: // a base: radar and starting aircraft come with the first one
                    _speed = DebugSettings.GetInt("ufoSpeed", 1);
                    Entity b = Bases(w).FirstOrDefault();
                    if (b == null)
                    {
                        var sys = w.GetSystem<GeoBaseSystem>();
                        foreach (Entity c in Cities(w))
                        {
                            Vector3 p = c.Position().value;
                            if (sys.CanBuildGeoBaseHere(p, true).Failed) { continue; }
                            b = sys.BuildGeoBase("Test Base", p);
                            break;
                        }
                    }
                    Log.Info("ufo: base " + Show(b));
                    Next(now, 4f);
                    return;
                case 1:
                    Spawn(w);
                    Next(now, 1f);
                    return;
                case 2:
                    _ufo = Ufos(w).LastOrDefault();
                    Log.Info("ufo: spawned " + (_ufo == null ? "NOTHING" : Show(_ufo)));
                    Next(now, 5f);
                    return;
                case 3:
                    if (Alive(_ufo) && !_ufo.DetectionState().isDetected)
                    {
                        Log.Info("ufo: radar did not see it, marking it detected");
                        var d = _ufo.DetectionState();
                        _ufo.AddDetectionState(true, true, d.isSticky, d.isQuantum);
                    }
                    else { Log.Info("ufo: detected by the game"); }
                    Next(now, 3f);
                    return;
                case 4:
                    if (DebugSettings.GetInt("ufoNoIntercept", 0) == 0) { Launch(w, squads, _ufo); }
                    Next(now, 1f);
                    return;
                case 5:
                    _wing = Wings(w).LastOrDefault();
                    Log.Info("ufo: interceptor " + (_wing == null ? "NONE" : Show(_wing)));
                    Next(now, PhotoProbe.On ? 20f : 3f);
                    return;
                case 6:
                    if (Alive(_wing))
                    {
                        Log.Info("ufo: calling the interceptor home");
                        XenonautSquadronSystem.MoveSquadronToTarget(_wing, _wing.HomeBase().Value);
                    }
                    Next(now, 1f);
                    return;
                case 7:
                    if (Alive(_wing) && now - _t0 < 90f) { _next = now + 0.5f; return; }
                    Log.Info("ufo: interceptor " + (Alive(_wing) ? "STILL OUT" : "gone from the map"));
                    Next(now, 2f);
                    return;
                case 8:
                    ShootDown(w);
                    Next(now, 5f);
                    return;
                case 9:
                    Log.Info("ufo: letting the crash site run out");
                    _speed = 2;
                    Next(now, 1f);
                    return;
            }
        }

        private static void Next(float now, float secs) { _step++; _next = now + secs; }

        /// <summary>At the city next to the base, or that many units away from the base on the way there (1920 units are the whole map).</summary>
        internal static void Spawn(World w, float away = 0f)
        {
            string file = DebugSettings.Get("ufoDef");
            if (string.IsNullOrEmpty(file)) { file = "ufo/ufo^infiltration_scout.json"; }
            var def = (UFOMissionDefinition)AssetReference.Asset<MissionDefinition>(
                file, (Enum)GameScreens.Strategy).Get().Copy();
            Entity b = Bases(w).First();
            Vector3 at = b.Position().value;
            Entity city = Cities(w).Where(c => (c.Position().value - at).sqrMagnitude > 0.01f)
                .OrderBy(c => (c.Position().value - at).sqrMagnitude).First();
            Vector3 from = city.Position().value;
            if (away > 0f) { from = at + (from - at).normalized * away; }
            def.SpawnRule = global::Strategy.Data.MissionSpawnRule.TargetPosition(from);
            def.LandChance = 0f;
            def.MinimumAirborneDuration = TimeSpan.FromHours(40); // still in the air when it is shot down
            Log.Info("ufo: asking for " + file + " at " + At(from) + " base at " + At(b));
            w.QueueEvent(new CreateMissionRequest
            {
                AutoStart = true,
                DefinitionRef = def.AsReference<MissionDefinition>(),
            });
        }

        internal static void Launch(World w, XenonautSquadronSystem squads, Entity ufo)
        {
            var sys = w.GetSystem<XenonautAircraftSystem>();
            foreach (Entity a in sys.GetXenonautAircraft())
            {
                Log.Info("ufo: aircraft " + Show(a) + " dropship="
                    + a.DropshipIdentifier().IsNot(Xenonauts.Common.Components.DropshipIdentifier.None()));
            }
            Entity jet = sys.GetXenonautAircraft().FirstOrDefault(a =>
                a.IsInAircraftStateMachine(AircraftStateMachineComponent.States.Grounded)
                && !a.DropshipIdentifier().IsNot(Xenonauts.Common.Components.DropshipIdentifier.None()));
            if (jet == null || !Alive(ufo)) { Log.Warn("ufo: nothing to launch or no target"); return; }
            var r = squads.CanCreateSquadronAndLaunch(new[] { jet }, ufo);
            Log.Info("ufo: launch " + Show(jet) + " allowed=" + r.Succeeded + " " + r.FormattedMessages);
            squads.CreateSquadronAndLaunch(new[] { jet }, ufo);
        }

        // What AirCombatMission.ProcessOutcomeForAliens does to a beaten squadron.
        private static void ShootDown(World w)
        {
            if (!Alive(_ufo)) { Log.Warn("ufo: gone before it could be shot down"); return; }
            Log.Info("ufo: shooting down " + Show(_ufo));
            if (_ufo.HasParticipatingMission())
            {
                var m = _ufo.ParticipatingMission().Value.Mission().As<IMissionWithStateActivity>();
                _ufo.DetachFromParticipatingMission();
                m.StateMissionFailure();
            }
            _ufo.TriggerAircraftStateMachine(AircraftStateMachineComponent.Triggers.Crash);
        }

        // Nobody can click a hidden game: close windows and undo the pauses they made.
        internal static void KeepClockRunning(World w, int speed)
        {
            var ui = w.GetSystem<StrategyUISystem>();
            StrategyUIStates s = ui.StateMachine.State;
            if (s != StrategyUIStates.GeoscapeMain)
            {
                Log.Info("ufo: closing window " + s);
                w.HandleTrigger(StrategyUITriggers.Hide);
            }
            var clock = w.GetSystem<TimeTransitionSystem>();
            if (clock.IsPaused()) { w.HandleEvent(TimeControlCommand.Resume(true)); }
            TimeControlCommand want = TimeControlCommand.SetSpeedTo(speed < 0 ? 1 : speed);
            if (clock.GameTimeAdvancePerUpdate != want.GameTimePerUpdate) { w.HandleEvent(want); }
        }

        private static void LogMap(World w, bool host)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (Entity e in w.FindAllEntitiesMatching(StrategyArchetypes.OnGeoscapeVisually)
                .Concat(Ufos(w)).Concat(Wings(w)).Distinct().OrderBy(e => e.ID))
            {
                if (e.Has<global::Strategy.Components.Geoscape.CityStateMachineComponent>()) { continue; }
                n++;
                if (n <= 14) { sb.Append(" | ").Append(Show(e)); }
            }
            string map = sb.ToString();
            if (map == _lastMap) { return; }
            _lastMap = map;
            Entity clock = w.FindAllEntitiesMatching(StrategyArchetypes.GeoscapeClock).FirstOrDefault();
            Log.Info("ufo: map " + (host ? "host" : "guest") + " geo="
                + (clock == null ? "?" : clock.GeoscapeDateTime().value.ToString("dd HH:mm:ss"))
                + " n=" + n + map);
        }

        internal static string Show(Entity e)
        {
            if (e == null) { return "null"; }
            if (!e.IsAlive()) { return "#" + e.ID + " dead"; }
            var sb = new StringBuilder("#").Append(e.ID);
            if (e.HasName()) { sb.Append(' ').Append(e.Name().value); }
            sb.Append(' ').Append(e.HasPosition() ? At(e) : "NOPOS");
            if (e.Has<AircraftStateMachineComponent>())
            {
                foreach (AircraftStateMachineComponent.States s in
                    Enum.GetValues(typeof(AircraftStateMachineComponent.States)))
                {
                    if (s != AircraftStateMachineComponent.States.Alive && e.IsInAircraftStateMachine(s)) { sb.Append(' ').Append(s); }
                }
            }
            if (e.HasDetectionState()) { sb.Append(" det=").Append(e.DetectionState().isDetected ? 1 : 0); }
            if (e.HasVisible()) { sb.Append(" vis=").Append(e.Visible().value ? 1 : 0); }
            if (e.Has<SquadronMembersLink>()) { sb.Append(" mem=").Append(e.SquadronMembers().Count()); }
            if (e.Has<global::Strategy.UI.Components.UI.GeoscapeIconsLink>())
            {
                sb.Append(" icons=").Append(e.GeoscapeIcons().Count());
            }
            return sb.ToString();
        }

        private static string At(Entity e) { return At(e.Position().value); }

        private static string At(Vector3 p) { return p.x.ToString("0.00") + "," + p.y.ToString("0.00"); }

        private static bool Alive(Entity e) { return e != null && e.IsAlive(); }

        internal static IEnumerable<Entity> Bases(World w) { return w.FindAllEntitiesMatching(StrategyArchetypes.GeoBase); }
        internal static IEnumerable<Entity> Cities(World w)
        {
            return w.FindAllEntitiesMatching(Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>());
        }
        internal static IEnumerable<Entity> Ufos(World w) { return w.FindAllEntitiesMatching(StrategyAircraftArchetypes.AlienSquadron); }
        private static IEnumerable<Entity> Wings(World w) { return w.FindAllEntitiesMatching(StrategyAircraftArchetypes.XenonautSquadron); }
    }
}
#endif
