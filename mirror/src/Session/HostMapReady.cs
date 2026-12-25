// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Diagnostics;
using Artitas;
using X2Coop.Mirror;
using Xenonauts.Common.Cleanup;

namespace X2Coop.Session
{
    /// <summary>
    /// Host: true once a freshly opened world map has cleaned up after its own start. A guest that
    /// was already waiting used to be let in on the first frames; the join then held the clock, the
    /// game never removed its leftovers, and the save it sent kept them on the guest for good.
    /// </summary>
    internal static class HostMapReady
    {
        private const int MinMs = 1000;
        private const int MaxMs = 15000; // never keep a guest out for longer than this

        private static readonly Stopwatch _open = new Stopwatch();
        private static WeakReference<World> _world;

        internal static bool Ready { get; private set; }

        internal static void Tick()
        {
            World w = ScreenGuard.IsOnStrategy ? ScreenGuard.StrategyWorld : null;
            World seen = null;
            if (_world != null) { _world.TryGetTarget(out seen); }
            if (!ReferenceEquals(w, seen))
            {
                _world = w != null ? new WeakReference<World>(w) : null;
                Ready = false;
                _open.Reset();
            }
            if (w == null || Ready || !SaveStreamer.WorldReady(w) || BattleReturn.ResultsOpen(w)) { return; }
            _open.Start();
            long ms = _open.ElapsedMilliseconds;
            if (ms < MinMs) { return; }
            int left = 0;
            foreach (Entity e in w.FindAllEntitiesMatching(Matcher.All<MarkedForCleanupGroup>())) { left++; }
            if (left > 0 && ms < MaxMs) { return; }
            Ready = true;
            Log.Info("session host: map ready for a guest after " + ms + "ms (leftovers=" + left + ")");
        }
    }
}
