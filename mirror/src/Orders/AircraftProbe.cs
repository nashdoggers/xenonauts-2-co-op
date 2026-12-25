#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Content;
using Common.FSM.Events;
using Strategy.Systems;
using UnityEngine;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Missions;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.Utils;
using States = Xenonauts.Strategy.Components.AircraftStateMachineComponent.States;
using Triggers = Xenonauts.Strategy.Components.AircraftStateMachineComponent.Triggers;

namespace X2Coop.Orders
{
    /// <summary>
    /// Test only. Guest: -x2coop.autoAircraft=ms plays a list of orders, at least ms apart.
    /// Host: -x2coop.aircraftHost=1 (2 = begin with the scout) plays the host's part: it calls the guest's second flight
    /// home (after the guest did the same), turns the switch off and on, spawns a scout, leaves the intercept window open for
    /// a while, and shoots the scout down. Both: -x2coop.traceAircraft=ms logs every squadron's
    /// place, to compare the two games.
    /// </summary>
    internal static class AircraftProbe
    {
        private static float _next, _nextTrace, _hostNext, _windowSince;
        private static int _step, _hostStep, _plane, _squadron, _flights, _tries;
        private static bool _flying;

        internal static void Tick(float now)
        {
            World w = Session.ScreenGuard.StrategyWorld;
            StrategyUISystem ui = w != null ? w.GetSystem<StrategyUISystem>() : null;
            if (ui == null || ui.StateMachine == null || ui.StateMachine.State == StrategyUIStates.Setup) { return; }
            try { Trace(w, now); } catch (Exception ex) { _nextTrace = now + 5f; Log.Exception("trace aircraft", ex); }
            try { AircraftButtonProbe.Tick(now); } catch (Exception ex) { Log.Exception("fly-buttons", ex); }
            try { Guest(now); } catch (Exception ex) { _step++; Log.Exception("dev aircraft step " + _step, ex); }
            try { Host(w, now); } catch (Exception ex) { _hostStep++; _hostNext = now + 2f; Log.Exception("dev aircraft host step " + _hostStep, ex); }
        }

        private static void Trace(World w, float now)
        {
            int ms = DebugSettings.GetInt("traceAircraft", 0);
            if (ms <= 0 || now < _nextTrace) { return; }
            _nextTrace = now + ms / 1000f;
            string p = string.Join("; ", w.GetSystem<XenonautAircraftSystem>().GetXenonautAircraft().Where(a => a.IsAlive()).Select(a =>
                a.Name().value + "=" + State(a) + "/" + (a.HasFuel() ? a.Fuel().Value.ToString("0") : "-")).ToArray());
            string s = string.Join("; ", w.GetSystem<XenonautSquadronSystem>().GetSquadrons()
                .Concat(w.FindAllEntitiesMatching(StrategyAircraftArchetypes.AlienSquadron)).Where(a => a.IsAlive()).Select(a =>
                a.Name().value + "@" + a.Position().value.x.ToString("0.0") + "," + a.Position().value.y.ToString("0.0")
                + (a.IsOnMission<ReturnToBaseMission>() ? " home" : a.IsOnMission() ? " out" : " idle")).ToArray());
            Log.Info("trace aircraft: ui=" + w.GetSystem<StrategyUISystem>().StateMachine.State + " [" + p + "] flying [" + s + "]");
        }

        private static string State(Entity a)
        {
            if (!a.HasAircraftStateMachine()) { return "?"; }
            foreach (States s in new[] { States.Grounded, States.UnderConstruction, States.Relocating, States.Replacing, States.Airborne, States.Dead })
            {
                if (a.IsInAircraftStateMachine(s)) { return s.ToString(); }
            }
            return "start";
        }

        // ---- guest ----

        private static AircraftItem Find(Func<AircraftItem, bool> f) { return AircraftGuest.View.Items.FirstOrDefault(f); }

        private static AircraftItem Item(int key) { return Find(i => i.Key == key); }

        private static void Raw(long sequence)
        {
            AircraftViewMsg v = AircraftGuest.View;
            AircraftLink.Send(AircraftLink.Runner.Transport.ServerPeerId, new AircraftOrderMsg
            {
                SessionId = v.SessionId, Epoch = v.Epoch, Sequence = sequence, Revision = v.Revision,
                Action = AircraftAction.Return, Units = new[] { _squadron },
            });
        }

        private static Vector2 Base(float dx, float dy)
        {
            World w = Session.ScreenGuard.StrategyWorld;
            Vector3 size = StrategyConstants.GEOSCAPE_DIMENSIONS, p = w.GetSystem<GeoBaseSystem>().GetAliveGeoBases().First().Position().value;
            return new Vector2(Mathf.Repeat(p.x + dx * size.x, size.x), Mathf.Clamp(p.y + dy * size.y, 0f, size.y));
        }

        private static void Guest(float now)
        {
            int ms = DebugSettings.GetInt("autoAircraft", 0);
            AircraftViewMsg v = AircraftGuest.View;
            if (ms <= 0 || v == null || now < _next || AircraftGuest.Waiting || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { return; }
            if (!v.Open && _step != 13) { return; } // step 14 is the one for a closed list
            if (_step < 21 && !Due(v)) { return; }
            if (_step >= 21) { return; }
            _next = now + ms / 1000f;
            _step++;
            Log.Info("dev: aircraft step " + _step + " rev=" + v.Revision + " list "
                + string.Join(" | ", v.Items.Select(i => i.Key + " " + i.Kind + (i.CanOrder ? "" : " (no)") + " " + i.Name + ": " + i.Status).ToArray()));
            Step(v);
        }

        /// <summary>The next step can go ahead.</summary>
        private static bool Due(AircraftViewMsg v)
        {
            switch (_step + 1)
            {
                case 1: return v.Items.Any(i => i.Kind == AircraftKind.Aircraft && i.CanOrder);
                case 11: return Item(_plane).CanOrder && Item(_plane).Status.Contains("100%"); // landed and full again
                case 12: return v.Items.Any(i => i.Kind == AircraftKind.Squadron);
                case 13: return Item(_squadron).Key == 0 || Item(_squadron).Status.StartsWith("returning");
                case 14: return !v.Open;
                case 15: return v.Open && v.Items.Any(i => i.Kind == AircraftKind.Ufo) && v.Items.Any(i => i.Kind == AircraftKind.Aircraft && i.CanOrder);
                case 16: return v.Items.Any(i => i.Kind == AircraftKind.Squadron) || AircraftGuest.LastAnswer != AircraftAnswer.Applied;
                case 18: return v.Items.Any(i => i.Kind == AircraftKind.Site && !i.Name.Contains("ATLAS"));
                default: return true;
            }
        }

        private static void Step(AircraftViewMsg v)
        {
            switch (_step)
            {
                case 1: // launch one aircraft to a point
                    _plane = Find(i => i.Kind == AircraftKind.Aircraft && i.CanOrder).Key;
                    AircraftGuest.Order(AircraftAction.Launch, new[] { _plane }, 0, Base(0.12f, 0f));
                    break;
                case 2: // the same aircraft again, while it flies: refused
                    AircraftGuest.Order(AircraftAction.Launch, new[] { _plane }, 0, Base(0.05f, 0f));
                    break;
                case 3: // somewhere else
                    _squadron = Find(i => i.Kind == AircraftKind.Squadron).Key;
                    AircraftGuest.Order(AircraftAction.Redirect, new[] { _squadron }, 0, Base(0.05f, 0.1f));
                    break;
                case 4: // off the map: refused
                    AircraftGuest.Order(AircraftAction.Redirect, new[] { _squadron }, 0, new Vector2(-50f, 1e5f));
                    break;
                case 5: // an unknown key: refused
                    AircraftGuest.Order(AircraftAction.Return, new[] { 1 }, 0, Vector2.zero);
                    break;
                case 6:
                    AircraftGuest.Order(AircraftAction.Return, new[] { _squadron }, 0, Vector2.zero);
                    break;
                case 7: // its own recall may be taken back
                    AircraftGuest.Order(AircraftAction.Redirect, new[] { _squadron }, 0, Base(0.1f, 0f));
                    break;
                case 8:
                    AircraftGuest.Order(AircraftAction.Return, new[] { _squadron }, 0, Vector2.zero);
                    break;
                case 9: // the same order twice: answered, not done again
                    AircraftLink.Send(AircraftLink.Runner.Transport.ServerPeerId, AircraftGuest.LastAsked);
                    break;
                case 10: // twelve orders at once: the host must ignore most
                    for (int i = 0; i < 12; i++) { Raw(900 + i); }
                    break;
                case 11: // second flight: the host calls this one home
                    AircraftGuest.Order(AircraftAction.Launch, new[] { _plane }, 0, Base(0.12f, 0f));
                    break;
                case 12: // the guest calls it home; the host's script then does the same
                    _squadron = Find(i => i.Kind == AircraftKind.Squadron).Key;
                    AircraftGuest.Order(AircraftAction.Return, new[] { _squadron }, 0, Vector2.zero);
                    _next = Time.realtimeSinceStartup + 0.3f;
                    break;
                case 13: // after that the guest may not turn it around
                    AircraftGuest.Order(AircraftAction.Redirect, new[] { _squadron }, 0, Base(0.1f, 0f));
                    break;
                case 14: // the host has turned it off
                    Raw(v.LastSequence + 1);
                    break;
                case 15: // the scout
                case 16:
                    if (_step == 16 && AircraftGuest.LastAnswer == AircraftAnswer.Applied) { break; }
                    if (_step == 16 && ++_tries < 20) { _step = 15; }
                    AircraftGuest.Order(AircraftAction.Launch, new[] { Find(i => i.Kind == AircraftKind.Aircraft && i.CanOrder).Key },
                        Find(i => i.Kind == AircraftKind.Ufo).Key, Vector2.zero);
                    break;
                case 17:
                    GeoscapePickingReport mid = MapPick.Look(new Vector2(Screen.width / 2f, Screen.height / 2f));
                    Log.Info("dev: map point under the middle of the screen " + (mid != null) + " " + (mid != null ? mid.WorldPosition : Vector2.zero));
                    break;
                case 18: // the crash site
                case 19:
                case 20: // each remaining aircraft in turn; the game decides which may go
                    AircraftItem[] ready = v.Items.Where(i => i.Kind == AircraftKind.Aircraft && i.CanOrder).ToArray();
                    AircraftItem site = Find(i => i.Kind == AircraftKind.Site && !i.Name.Contains("ATLAS"));
                    if (ready.Length == 0 || site.Key == 0) { Log.Info("dev: nothing to send or no site"); break; }
                    AircraftGuest.Order(AircraftAction.Launch, new[] { ready[_step % ready.Length].Key }, site.Key, Vector2.zero);
                    break;
            }
        }

        // ---- host ----

        private static void Host(World w, float now)
        {
            NetTransport t = AircraftLink.Runner.Transport;
            if (DebugSettings.GetInt("aircraftHost", 0) == 0 || t == null || t.CurrentRole != NetTransport.Role.Host
                || Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze) { return; }
            if (_hostStep == 0 && DebugSettings.GetInt("aircraftHost", 0) == 2) { _hostStep = 2; } // only the scout, at once
            Windows(w, now);
            Entity s = w.GetSystem<XenonautSquadronSystem>().GetSquadrons().FirstOrDefault(a => a.IsAlive() && a.HasSquadronMembers());
            if ((s != null) != _flying) { _flying = s != null; if (_flying) { _flights++; } _hostNext = Mathf.Max(_hostNext, now + 0.2f); }
            if (now < _hostNext) { return; }
            Entity ufo = w.FindAllEntitiesMatching(StrategyAircraftArchetypes.AlienSquadron).LastOrDefault(a => a.IsAlive());
            switch (_hostStep)
            {
                case 0: // the guest's second flight, already called home by the guest: the host does so too, as its own button would
                    if (_flights < 2 || s == null || !s.IsOnMission<ReturnToBaseMission>()) { return; }
                    Log.Info("dev: host calls the squadron home");
                    XenonautSquadronSystem.MoveTo(s, s.HomeBase().Value);
                    Next(now, 5f);
                    return;
                case 1:
                    if (_flying) { return; }
                    AircraftLink.Allow(false);
                    Next(now, 5f);
                    return;
                case 2:
                    if (!w.GetSystem<GeoBaseSystem>().GetAliveGeoBases().Any()) { return; }
                    AircraftLink.Allow(true);
                    Spawn(w);
                    Next(now, 2f);
                    return;
                case 3:
                    if (ufo == null) { return; }
                    if (!ufo.DetectionState().isDetected)
                    {
                        var d = ufo.DetectionState();
                        ufo.AddDetectionState(true, true, d.isSticky, d.isQuantum);
                    }
                    Log.Info("dev: scout " + ufo.Name().value + " seen");
                    Next(now, 1f);
                    return;
                case 4: // let the guest's aircraft fly at it for a while, then bring it down
                    if (!_flying || ufo == null) { return; }
                    Next(now, 14f);
                    return;
                case 5:
                    if (ufo == null) { Log.Info("dev: scout gone"); Next(now, 1f); return; }
                    Log.Info("dev: host shoots the scout down");
                    if (ufo.HasParticipatingMission())
                    {
                        var m = ufo.ParticipatingMission().Value.Mission().As<IMissionWithStateActivity>();
                        ufo.DetachFromParticipatingMission();
                        m.StateMissionFailure();
                    }
                    ufo.TriggerAircraftStateMachine(Triggers.Crash);
                    Next(now, 1f);
                    return;
            }
        }

        private static void Next(float now, float secs) { _hostStep++; _hostNext = now + secs; }

        // Nobody can click a hidden game. Windows stay for 5 s, so the guest meets a busy host too.
        private static void Windows(World w, float now)
        {
            var ui = w.GetSystem<StrategyUISystem>();
            if (ui.StateMachine.State == StrategyUIStates.GeoscapeMain) { _windowSince = 0f; return; }
            if (_windowSince == 0f) { _windowSince = now; Log.Info("dev: host window " + ui.StateMachine.State); return; }
            if (now - _windowSince < 5f) { return; }
            _windowSince = 0f;
            Log.Info("dev: host closes window " + ui.StateMachine.State);
            w.HandleTrigger(StrategyUITriggers.Hide);
            if (w.GetSystem<TimeTransitionSystem>().IsPaused()) { w.HandleEvent(TimeControlCommand.Resume(true)); }
            w.HandleEvent(TimeControlCommand.SetSpeedTo(DebugSettings.GetInt("hashResumeSpeed", 1)));
        }

        private static void Spawn(World w)
        {
            var def = (UFOMissionDefinition)AssetReference.Asset<MissionDefinition>("ufo/ufo^infiltration_scout.json", (Enum)GameScreens.Strategy).Get().Copy();
            Vector3 at = w.GetSystem<GeoBaseSystem>().GetAliveGeoBases().First().Position().value;
            Entity city = w.FindAllEntitiesMatching(Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>())
                .Where(c => (c.Position().value - at).sqrMagnitude > 900f).OrderBy(c => (c.Position().value - at).sqrMagnitude).First();
            def.SpawnRule = global::Strategy.Data.MissionSpawnRule.TargetPosition(city.Position().value);
            def.LandChance = 0f;
            Log.Info("dev: scout asked for at " + city.Position().value);
            w.QueueEvent(new CreateMissionRequest { AutoStart = true, DefinitionRef = def.AsReference<MissionDefinition>() });
        }
    }
}
#endif
