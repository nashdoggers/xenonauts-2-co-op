// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using Artitas;
using Strategy.Data.EntityEffects;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Replication;
using X2Coop.Session;
using Xenonauts.Strategy.Components;

namespace X2Coop.Probes
{
    /// <summary>
    /// -x2coop.timelineFlipMs=N, host: every N ms the campaign's last wave (a year and more away) is switched off, then on
    /// again, in place, as the game does with a wave that has come. A run then has as many changes as wanted.
    /// Compare with -x2coop.timelineFlags=0 on the host, which sends the timeline whole each time, as 0.2.0 did.
    /// </summary>
    internal static class TimelineProbe
    {
        private static float _next = -1f;
        private static int _n;

        internal static void Tick(Runtime.Runner runner)
        {
            int ms = DebugSettings.GetInt("timelineFlipMs", 0);
            if (ms <= 0 || runner.Transport == null || runner.Transport.CurrentRole != Net.NetTransport.Role.Host) { return; }
            try
            {
                World w = ScreenGuard.StrategyWorld;
                if (w == null || w.Disposed || !SessionHost.HasGuest || MirrorState.HostJoinFreeze || DeltaSender.PosSent == 0 || WorldHash.Busy) { return; }
                float now = Time.realtimeSinceStartup;
                if (_next < 0f) { _next = now + ms / 1000f; }
                if (now < _next) { return; }
                _next = now + ms / 1000f;
                foreach (Entity e in w.FindAllEntitiesMatching(Matcher.All<TimelineComponent>()))
                {
                    var steps = new List<PrerequisiteClockStepEffect>();
                    InPlaceMark.Steps(e.Timeline(), steps);
                    if (steps.Count < TimelineFlags.MinSteps) { continue; }
                    PrerequisiteClockStepEffect last = steps[steps.Count - 1];
                    last.Active = !last.Active;
                    int on = 0;
                    foreach (PrerequisiteClockStepEffect s in steps) { if (s.Active) { on++; } }
                    Log.Info("timeline-probe: change " + ++_n + " entity=" + e.ID + " steps=" + steps.Count + " active=" + on);
                }
            }
            catch (Exception ex) { Log.Exception("timeline probe", ex); }
        }
    }
}
#endif
