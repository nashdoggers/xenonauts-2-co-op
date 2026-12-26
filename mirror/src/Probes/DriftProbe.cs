#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using Artitas;
using Common.FSM.Events;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using X2Coop.Replication;
using X2Coop.Runtime;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Probes
{
    /// <summary>
    /// Test only, for DriftWatch.
    /// Guest: -x2coop.driftBreak=1 damages its own world once (a component removed, one replaced
    /// by another entity's value, an entity deleted). -x2coop.driftFalse=1 keeps reporting one
    /// difference that is not there, so that resending cannot help.
    /// Host: -x2coop.autoHide=speed closes every popup and sets that speed, so a hidden game keeps running.
    /// -x2coop.pauseAtMs=n pauses the clock for good after n ms.
    /// </summary>
    internal static class DriftProbe
    {
        private static bool _broken;
        private static int _checks, _falseEntity = -1, _falseKey;
        private static float _next, _hostSince = -1f;
        private static bool _paused, _kept;

        internal static void BeforeCompare(World w, EntityIdMap map, DriftCheckMsg m)
        {
            _checks++;
            if (_broken || _checks < 3 || m.From > m.To || DebugSettings.GetInt("driftBreak", 0) == 0) { return; }
            var picks = new List<int>();
            for (int i = 0; i + 1 < m.Data.Length;)
            {
                int host = m.Data[i++], n = m.Data[i++];
                int gid = map.GuestIdLive(host);
                if (gid >= 0 && n > 3) { picks.Add(gid); }
                if (n > 0) { i += 2 * n; }
            }
            if (picks.Count < 3) { return; }
            _broken = true;
            int cid = Pick(w, picks[0], -1);
            Log.Info("drift-probe: remove " + w.ComponentManager.FindComponentType(cid) + " from guest entity " + picks[0]);
            w.ComponentManager.RemoveComponent(picks[0], cid);
            for (int k = 1; k + 1 < picks.Count; k++)
            {
                for (int c = 0; c < w.ComponentManager.Components.Count; c++)
                {
                    IComponent a = w.ComponentManager.GetComponent(picks[k], c), b = w.ComponentManager.GetComponent(picks[k + 1], c);
                    Type t = w.ComponentManager.FindComponentType(c);
                    if (a == null || b == null || a.Equals(b) || t == null || !(t.Name == "NameComponent" || t.Name == "DescriptionComponent" || t.Name == "PositionComponent")) { continue; }
                    Log.Info("drift-probe: replace " + t + " on guest entity " + picks[k]);
                    w.ComponentManager.AddComponent(picks[k], c, b.Copy());
                    k = picks.Count;
                    break;
                }
            }
        }

        private static int Pick(World w, int gid, int after)
        {
            for (int c = after + 1; c < w.ComponentManager.Components.Count; c++)
            {
                Type t = w.ComponentManager.GetComponent(gid, c) != null ? w.ComponentManager.FindComponentType(c) : null;
                if (t != null && !Mirror.Whitelist.Contains(t) && !Mirror.MirrorFirewall.IsTypeExcluded(t) && t.Name != "TemplateReferenceComponent") { return c; }
            }
            return 0;
        }

        internal static void AfterCompare(DriftCheckMsg m, List<int> diffs)
        {
            FixmapProbe.AfterCompare(m, diffs);
            if (DebugSettings.GetInt("driftFalse", 0) == 0) { return; }
            for (int i = 0; i + 1 < m.Data.Length;)
            {
                int host = m.Data[i++], n = m.Data[i++];
                for (int k = 0; k < n; k++, i += 2)
                {
                    if (_falseEntity < 0 && m.Data[i + 1] != 0 && host > 50) { _falseEntity = host; _falseKey = m.Data[i]; }
                    if (host == _falseEntity && m.Data[i] == _falseKey) { diffs.Add(host); diffs.Add(_falseKey); diffs.Add(1); }
                }
            }
        }

        // The empty test campaign is lost within minutes. Without the game-over screen it keeps running.
        private static void KeepAlive()
        {
            if (_kept) { return; }
            _kept = true;
            var pre = new HarmonyMethod(typeof(DriftProbe), nameof(NoGameOver));
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(StrategyGameOverSystem)))
            {
                if (m.Name == "TryStartGameOver") { new Harmony("x2coop.probe.drift").Patch(m, pre); }
            }
        }

        private static bool NoGameOver() { return false; }

        internal static void HostTick(Runner r)
        {
            int speed = DebugSettings.GetInt("autoHide", -1), pauseAt = DebugSettings.GetInt("pauseAtMs", 0);
            if ((speed < 0 && pauseAt == 0) || r.Transport == null || r.Transport.CurrentRole != NetTransport.Role.Host || Time.realtimeSinceStartup < _next) { return; }
            _next = Time.realtimeSinceStartup + 1f;
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null || w.Disposed || !Session.SessionHost.HasGuest || Mirror.MirrorState.HostJoinFreeze) { return; }
            if (_hostSince < 0f) { _hostSince = Time.realtimeSinceStartup; }
            var ui = w.GetSystem<StrategyUISystem>();
            var time = w.GetSystem<TimeTransitionSystem>();
            if (ui == null || ui.StateMachine == null || time == null) { return; }
            KeepAlive();
            foreach (object el in w.GetSystem<Xenonauts.Common.UI.Systems.CharacterDialogueSystem>().GetElements())
            {
                var d = el as Common.UI.Elements.CharacterDialogueElement;
                if (d != null && d.IsVisible) { AccessTools.Method(typeof(Common.UI.Elements.CharacterDialogueElement), "SkipCharacterDialogue").Invoke(d, null); }
            }
            StrategyUIStates s = ui.StateMachine.State;
            if (s != StrategyUIStates.GeoscapeMain && s != StrategyUIStates.Setup && s != StrategyUIStates.StrategyMenu)
            {
                Log.Info("drift-probe: closing " + s);
                w.QueueTrigger(StrategyUITriggers.Hide);
                return;
            }
            if (pauseAt > 0 && (Time.realtimeSinceStartup - _hostSince) * 1000f > pauseAt)
            {
                if (!_paused) { _paused = true; Log.Info("drift-probe: pausing for good"); w.HandleEvent(TimeControlCommand.Pause()); }
                return;
            }
            if (speed > 0 && time.IsPaused() && Time.realtimeSinceStartup - _hostSince > 8f)
            {
                Log.Info("drift-probe: clock was stopped, speed " + speed + " logic=" + w.GetSystem<StrategyLogicSystem>().StateMachine.State
                    + " count=" + AccessTools.Field(typeof(TimeTransitionSystem), "_pauseCounter").GetValue(time));
                w.HandleEvent(TimeControlCommand.Resume(forceResume: true));
                w.HandleEvent(TimeControlCommand.SetSpeedTo(speed));
            }
        }
    }
}
#endif
