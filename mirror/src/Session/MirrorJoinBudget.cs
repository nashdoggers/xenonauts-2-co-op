// Chungus integration: Nash Doggers. Original strategy mirror: chuanman2707,
// https://github.com/chuanman2707/Xenonauts-2-Multiplayer @ 16b69f17d6e3ee5a253ca7fecd15d940693db616.
using System;

namespace X2Coop.Session
{
    // Host knows its own serialization/enqueue progress, not the guest's load progress.
    // A byte receipt is never a Ready and cannot extend or release this cutoff.
    internal sealed class MirrorJoinBudget
    {
        internal const int HostWorldMs = 60000;
        internal const int GuestPhaseMs = 120000; // AwaitWorld and AwaitReady each have this limit
        internal const int OverheadMs = 60000; // offer delay, serialization, transit and final control reply together
        internal const int HostFreezeMs = HostWorldMs + 2 * GuestPhaseMs + OverheadMs;

        private bool armed;
        private Guid session;
        private int peer;
        private long startMs;

        // Unguarded developer probe builds retain accelerated timing overrides. The
        // release diagnostic is fixed and finite on both sides, independent of local env.
        internal static int Setting(string key, int fallback)
        {
#if X2COOP_PROBES
            return DebugSettings.GetInt(key, fallback);
#else
            return fallback;
#endif
        }

        internal void Begin(Guid sid, int peerId, bool continuouslyFrozen, long nowMs)
        {
            if (armed && continuouslyFrozen && session == sid && peer == peerId) return;
            armed = true;
            startMs = nowMs;
            session = sid;
            peer = peerId;
        }

        // Stopwatch.ElapsedMilliseconds is the only production source; no wall-clock deadlines.
        internal long Elapsed(long nowMs)
        {
            return armed && nowMs >= startMs ? nowMs - startMs : 0;
        }

        internal bool Expired(long nowMs, int limitMs)
        {
            return armed && limitMs > 0 && Elapsed(nowMs) >= limitMs;
        }

        internal void Reset()
        {
            armed = false;
            session = Guid.Empty;
            peer = -1;
            startMs = 0;
        }
    }
}
