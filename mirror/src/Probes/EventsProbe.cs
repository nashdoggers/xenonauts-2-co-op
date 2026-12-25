#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Artitas;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Components.MainBase;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Probes
{
    /// <summary>
    /// Campaign events on demand, to see what a joined guest makes of them. Probe builds only.
    ///   -x2coop.events=8:month,10:research,...   host: "seconds after the previous step":"action[:arg]"
    ///   -x2coop.eventsDismissMs=N                either side: close popups and skip dialogue every N ms
    ///   -x2coop.eventsSpeed=N                    host: go back to this speed after a popup stopped time
    ///   -x2coop.eventsSnapMs=N                   either side: one "ev snap" line with the values to compare
    /// Actions: month, research, finish:NAME, cash:N (set), relations:N (set), mission:PATH, lose, speed:N, snap.
    /// </summary>
    internal static class EventsProbe
    {
        private static readonly BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static List<KeyValuePair<float, string>> _steps;
        private static int _next;
        private static float _due, _nextDismiss, _nextSnap, _nextSpeed;
        private static bool _patched;

        internal static void Tick(Runtime.Runner runner)
        {
            if (DebugSettings.Get("events") == null && DebugSettings.GetInt("eventsSnapMs", 0) == 0) { return; }
            try
            {
                Patch();
                World w = Session.ScreenGuard.StrategyWorld;
                if (w == null || w.IsMutationDelayed()) { return; }
                float now = Time.realtimeSinceStartup;
                bool host = runner.Transport != null && runner.Transport.CurrentRole == Net.NetTransport.Role.Host;
                if (!host && !Mirror.MirrorState.Active) { return; }
                int snap = DebugSettings.GetInt("eventsSnapMs", 0);
                if (snap > 0 && now >= _nextSnap) { _nextSnap = now + snap / 1000f; Snap(w); }
                int dismiss = DebugSettings.GetInt("eventsDismissMs", 0);
                // -x2coop.eventsDismissLate=1: the host leaves its popups open until the guest's map is live.
                bool early = host && DebugSettings.GetInt("eventsDismissLate", 0) != 0
                    && (Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze || Replication.DeltaSender.PosSent == 0);
                if (early) { _nextDismiss = now + dismiss / 1000f; }
                if (dismiss > 0 && now >= _nextDismiss) { _nextDismiss = now + dismiss / 1000f; Dismiss(w); }
                if (!host) { return; }
                if (Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze
                    || Replication.DeltaSender.PosSent == 0) { return; }
                int speed = DebugSettings.GetInt("eventsSpeed", 0);
                if (speed > 0 && now >= _nextSpeed)
                {
                    _nextSpeed = now + 1f;
                    var time = w.GetSystem<TimeTransitionSystem>();
                    if (time.GameTimeAdvancePerUpdate == TimeSpan.Zero) { w.HandleEvent(TimeControlCommand.SetSpeedTo(speed)); }
                }
                Step(w, now);
            }
            catch (Exception ex) { Log.Exception("events probe", ex); }
        }

        private static void Step(World w, float now)
        {
            if (_steps == null)
            {
                _steps = new List<KeyValuePair<float, string>>();
                foreach (string s in (DebugSettings.Get("events") ?? "").Split(','))
                {
                    int c = s.IndexOf(':');
                    if (c > 0) { _steps.Add(new KeyValuePair<float, string>(float.Parse(s.Substring(0, c)), s.Substring(c + 1))); }
                }
            }
            if (_next >= _steps.Count) { return; }
            if (_due == 0f) { _due = now + _steps[_next].Key; return; }
            if (now < _due) { return; }
            string act = _steps[_next++].Value;
            _due = 0f;
            int k = act.IndexOf(':');
            string arg = k > 0 ? act.Substring(k + 1) : null;
            Log.Info("ev step " + act);
            Snap(w);
            try { Do(w, k > 0 ? act.Substring(0, k) : act, arg); }
            catch (Exception ex) { Log.Exception("events step " + act, ex); }
            Snap(w);
        }

        private static void Do(World w, string act, string arg)
        {
            Entity clock = One(w, StrategyArchetypes.GeoscapeClock);
            switch (act)
            {
                case "month":
                {
                    // Move the clock to five minutes before the next monthly step. The game then makes it itself.
                    var steps = clock.GeoscapeClockSteps();
                    foreach (ClockStep key in steps.Keys.ToList())
                    {
                        if (!key.Is(ClockStep.Monthly())) { continue; }
                        DateTime due = steps[key].X + steps[key].Y;
                        Log.Info("ev month last=" + steps[key].X + " span=" + steps[key].Y + " due=" + due);
                        clock.AddGeoscapeDateTime(due.AddMinutes(-5));
                    }
                    return;
                }
                case "research":
                {
                    foreach (Entity q in Find(w, StrategyArchetypes.ProjectQueue))
                    {
                        if (q.ProjectQueue().Count() > 0) { continue; }
                        Entity p = Find(w, StrategyArchetypes.Project).FirstOrDefault(x => x.HasProjectType()
                            && x.ProjectType().value == ProjectType.Research().value
                            && q.ProjectQueue().CanEnqueueProjectSlow(q, x).Succeeded);
                        if (p == null) { continue; }
                        q.ProjectQueue().EnqueueProject(q, p);
                        Log.Info("ev queued " + Label(p) + " q=" + q.ID);
                    }
                    Entity t = Find(w, StrategyArchetypes.ProjectTask).FirstOrDefault(x => x.ProjectStateMachine()
                        .IsInState(ProjectStateMachineComponent.States.InProgress)
                        && ((Entity)x.Project()).ProjectType().value == ProjectType.Research().value);
                    if (t == null) { Log.Warn("ev no research in progress"); return; }
                    Log.Info("ev finishing task=" + t.ID + " " + Label(t.Project()));
                    t.ProgressPointsToMaximum();
                    return;
                }
                case "finish":
                {
                    Entity p = Find(w, StrategyArchetypes.Project).FirstOrDefault(x => x.HasName()
                        && string.Equals(x.Name().value.Replace(" ", ""), arg, StringComparison.OrdinalIgnoreCase));
                    if (p == null) { Log.Warn("ev no project " + arg); return; }
                    Entity t = Find(w, StrategyArchetypes.ProjectTask).FirstOrDefault(x => x.HasProject() && (Entity)x.Project() == p);
                    Log.Info("ev finish " + Label(p) + " task=" + (t == null ? -1 : t.ID));
                    if (t == null)
                    {
                        // What an automatic project does when its prerequisites are met.
                        typeof(ProjectSystem).GetMethod("TryStartAutomaticProject", All).Invoke(w.GetSystem<ProjectSystem>(), new object[] { p });
                        t = Find(w, StrategyArchetypes.ProjectTask).FirstOrDefault(x => x.HasProject() && (Entity)x.Project() == p);
                        Log.Info("ev auto task=" + (t == null ? -1 : t.ID));
                    }
                    if (t != null && t.ProjectStateMachine().IsInState(ProjectStateMachineComponent.States.InProgress)) { t.ProgressPointsToMaximum(); }
                    return;
                }
                case "cash":
                {
                    // Set, not add: DeltaCash stops at the minimum, and defeat needs a debt.
                    Entity player = One(w, StrategyArchetypes.FundingReportStorage);
                    float cash = float.Parse(arg);
                    player.AddCash(Math.Min(cash, player.Cash().Minimum), cash, player.Cash().Maximum);
                    return;
                }
                case "relations":
                {
                    Entity region = Find(w, StrategyArchetypes.PoliticalGeoRegion).OrderBy(x => x.ID).First();
                    var now = region.RegionalRelations();
                    float to = float.Parse(arg);
                    Log.Info("ev relations " + Label(region) + " " + now.Minimum + ".." + now.Value + ".." + now.Maximum + " to " + to);
                    region.AddRegionalRelations(Math.Min(to, now.Minimum), to, Math.Max(to, now.Maximum));
                    return;
                }
                case "mission":
                {
                    var def = Common.Content.AssetReference.Asset<Xenonauts.Strategy.Data.MissionDefinition>(
                        arg, (Enum)Xenonauts.GameScreens.Strategy, default(Common.Content.DataStructures.Source), null,
                        Artitas.Utils.Optional.None);
                    w.QueueEvent(new global::Strategy.Systems.CreateMissionRequest { DefinitionRef = def, AutoStart = true });
                    return;
                }
                case "lose":
                {
                    var over = w.GetSystem<StrategyGameOverSystem>();
                    Entity g = Find(w, Xenonauts.XenonautsArchetypes.GameOver).FirstOrDefault(x => arg == "victory"
                        && x.HasGameOverType() && x.GameOverType().Is(Xenonauts.Common.GameOvers.GameOverType.Victory()))
                        ?? Find(w, Xenonauts.XenonautsArchetypes.GameOver).FirstOrDefault(x => x.HasName()
                        && x.Name().value.IndexOf(arg ?? "funding", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? Find(w, Xenonauts.XenonautsArchetypes.GameOver).First();
                    Log.Info("ev game over " + Label(g));
                    w.HandleEvent(new Xenonauts.Common.GameOvers.StartGameOverCommand { GameOver = g });
                    return;
                }
                case "speed":
                    w.HandleEvent(TimeControlCommand.SetSpeedTo(int.Parse(arg)));
                    return;
                case "snap":
                    return;
                default:
                    Log.Warn("ev unknown " + act);
                    return;
            }
        }

        // ---- values both sides should agree on --------------------------------

        private static void Snap(World w)
        {
            var sb = new StringBuilder("ev snap");
            try
            {
                Entity clock = One(w, StrategyArchetypes.GeoscapeClock);
                Entity p = One(w, StrategyArchetypes.FundingReportStorage);
                sb.Append(" date=").Append(clock.GeoscapeDateTime().value.ToString("MM-dd_HH:mm"));
                sb.Append(" cash=").Append(p.Cash().Value.ToString("0"));
                sb.Append(" reports=").Append(p.FundingReports().Count());
                sb.Append(" loss=");
                foreach (Entity o in Find(w, Xenonauts.XenonautsArchetypes.Objectives))
                {
                    foreach (var x in o.Objectives())
                    {
                        var f = x as Xenonauts.GroundCombat.Systems.Objectives.FundingStrategyObjective;
                        if (f != null) { sb.Append(f.LossCounter).Append('/'); }
                    }
                }
                sb.Append(" regions=");
                foreach (Entity r in Find(w, StrategyArchetypes.PoliticalGeoRegion).OrderBy(x => x.ID))
                {
                    sb.Append(r.RegionalRelations().Value.ToString("0.0")).Append(r.RelationshipStatus()).Append(' ');
                }
                List<Entity> proj = Find(w, StrategyArchetypes.Project);
                sb.Append("proj=").Append(proj.Count)
                    .Append(" unlocked=").Append(proj.Count(x => x.UnlockedStateMachine().IsInState(Common.Components.UnlockedStateMachineComponent.States.Unlocked)))
                    .Append(" done=").Append(proj.Sum(x => x.HasProjectFinishedDateTime() ? x.ProjectFinishedDateTime().Count() : 0));
                sb.Append(" tasks=").Append(string.Join("/", Find(w, StrategyArchetypes.ProjectTask)
                    .GroupBy(x => x.ProjectStateMachine().State.ToString()).OrderBy(x => x.Key).Select(x => x.Key + x.Count()).ToArray()));
                List<Entity> items = Find(w, StrategyArchetypes.Items);
                sb.Append(" items=").Append(items.Count).Append('q').Append(items.Sum(x => x.HasQuantity() ? x.Quantity().Value : 0f).ToString("0"));
                sb.Append(" missions=").Append(Find(w, StrategyArchetypes.Mission).Count);
                sb.Append(" timelines=").Append(Find(w, StrategyArchetypes.Timeline).Count);
                sb.Append(" notes=").Append(Find(w, StrategyArchetypes.UnarchivedNotification).Count);
                sb.Append(" ents=").Append(w.EntityManager.AliveEntitiesCount());
                var ui = w.GetSystem<StrategyUISystem>();
                sb.Append(" ui=").Append(UiState(ui));
                sb.Append(" queued=").Append(ui.TriggerQueueStack.Sum(x => x.Count));
                sb.Append(" pause=").Append(typeof(TimeTransitionSystem).GetField("_pauseCounter", All).GetValue(w.GetSystem<TimeTransitionSystem>()));
                sb.Append(" creates=").Append(Mirror.MirrorFirewall.CascadeCreates).Append('+').Append(Mirror.MirrorFirewall.GuestLocalCreates);
            }
            catch (Exception ex) { sb.Append(" !").Append(ex.GetType().Name).Append(' ').Append(ex.Message); }
            Log.Info(sb.ToString());
        }

        private static object UiState(object fsm)
        {
            object sm = AccessTools.Property(fsm.GetType(), "StateMachine").GetValue(fsm, null);
            return AccessTools.Property(sm.GetType(), "State").GetValue(sm, null);
        }

        // ---- stand-in for the player's clicks ---------------------------------

        private static void Dismiss(World w)
        {
            var ui = w.GetSystem<StrategyUISystem>();
            object st = UiState(ui);
            foreach (object el in w.GetSystem<Xenonauts.Common.UI.Systems.CharacterDialogueSystem>().GetElements())
            {
                var d = el as Common.UI.Elements.CharacterDialogueElement;
                if (d != null && d.IsVisible) { AccessTools.Method(typeof(Common.UI.Elements.CharacterDialogueElement), "SkipCharacterDialogue").Invoke(d, null); }
            }
            if ((StrategyUIStates)st == StrategyUIStates.GeoscapeMain || (StrategyUIStates)st == StrategyUIStates.Setup) { return; }
            Log.Info("ev dismiss " + st);
            Common.FSM.Events.WorldExtensions.QueueTrigger(w, StrategyUITriggers.Hide);
        }

        // ---- what ran, and in which world -------------------------------------

        private static void Patch()
        {
            if (_patched) { return; }
            _patched = true;
            var h = new Harmony("x2coop.probe.events");
            On(h, typeof(ProjectSystem), "TriggerProjectFinished", nameof(FinishedPre), nameof(FinishedPost));
            On(h, typeof(StrategyUISystem), "TriggerModalEventOnFSM", nameof(ModalPre), null);
            On(h, typeof(StrategyUISystem), "OnEnterStateListener", nameof(EnterPre), null);
            On(h, typeof(Xenonauts.Common.GameOvers.GameOverSystem), "TryStartGameOver", nameof(GameOverPre), null);
            On(h, typeof(Common.Ink.InkSystem), "EndStory", nameof(InkPre), null);
            On(h, typeof(Common.Ink.InkSystem), "HandleSkipStory", nameof(InkSkipPre), null);
            On(h, typeof(NotificationSystem), "OnNotificationCreated", nameof(NotePre), null);
        }

        private static void On(Harmony h, Type t, string name, string pre, string post)
        {
            MethodInfo m = AccessTools.DeclaredMethod(t, name);
            if (m == null) { Log.Warn("ev no method " + name); return; }
            h.Patch(m, pre == null ? null : new HarmonyMethod(typeof(EventsProbe), pre), post == null ? null : new HarmonyMethod(typeof(EventsProbe), post));
        }

        private static string Side(BaseSystem s)
        {
            return ReferenceEquals(s.World, Session.SaveReceiver.MirrorWorld) ? "MIRROR inScope=" + Replication.StateApplier.InScope : "local";
        }

        private static void FinishedPre(ProjectSystem __instance, Entity __0, out long __state)
        {
            __state = Mirror.MirrorFirewall.CascadeCreates + Mirror.MirrorFirewall.GuestLocalCreates;
            Log.Info("ev TriggerProjectFinished " + Side(__instance) + " task=" + __0.ID + " " + (__0.HasProject() ? Label(__0.Project()) : "?"));
        }

        private static void FinishedPost(ProjectSystem __instance, Entity __0, long __state)
        {
            Log.Info("ev TriggerProjectFinished done task=" + __0.ID + " state=" + __0.ProjectStateMachine().State
                + " entitiesCreated=" + (Mirror.MirrorFirewall.CascadeCreates + Mirror.MirrorFirewall.GuestLocalCreates - __state));
        }

        private static void ModalPre(StrategyUISystem __instance, object __0)
        {
            object[] p = (__0 as Common.FSM.Events.IParameterizedTriggerCommand)?.Parameters;
            Log.Info("ev modal queued " + Side(__instance) + " " + (p != null && p.Length > 1 ? p[1] + " " + p[0] : "?"));
        }

        private static void EnterPre(StrategyUISystem __instance, object __1)
        {
            Log.Info("ev ui enter " + Side(__instance) + " " + (__1 != null ? __1.GetType().Name : "-"));
        }

        private static bool GameOverPre(BaseSystem __instance, Xenonauts.Common.GameOvers.StartGameOverCommand __0)
        {
            // -x2coop.eventsKeepGoing=1: a new campaign is lost on day 4 unless someone fights the ATLAS mission.
            bool skip = DebugSettings.GetInt("eventsKeepGoing", 0) != 0 && Label(__0.GameOver).Contains("ATLAS");
            Log.Info("ev game over starts " + Side(__instance) + " " + Label(__0.GameOver) + " skipped=" + skip);
            return !skip;
        }

        private static void InkPre(BaseSystem __instance)
        {
            Log.Info("ev story ended " + Side(__instance));
        }

        private static void InkSkipPre(BaseSystem __instance)
        {
            Log.Info("ev story skipped " + Side(__instance));
        }

        private static void NotePre(NotificationSystem __instance, Entity __0)
        {
            Log.Info("ev note " + Side(__instance) + " e=" + __0.ID + " " + (__0.HasNotificationID() ? __0.NotificationID().ToString() : "no id")
                + " sm=" + (__0.HasNotificationStateMachine() ? __0.NotificationStateMachine().State.ToString() : "none"));
        }

        // ---- helpers ----------------------------------------------------------

        private static string Label(Entity e)
        {
            return e == null ? "null" : e.ID + (e.HasName() ? "'" + e.Name().value + "'" : "");
        }

        private static List<Entity> Find(World w, Archetype a)
        {
            return w.FindAllEntitiesMatching(a).ToList();
        }

        private static Entity One(World w, Archetype a)
        {
            return w.FindAllEntitiesMatching(a).First();
        }
    }
}
#endif
