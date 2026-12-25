// Game-free deterministic contract tests for X2Coop.Session.MirrorJoinBudget (no clocks/sleeps).
using System;
using X2Coop.Session;

namespace X2Coop.Tests
{
    internal static class TimingCases
    {
        internal static void Run(Action<string, bool> check)
        {
            var a = new Guid("00112233-4455-6677-8899-aabbccddeeff");
            var b = new Guid("10112233-4455-6677-8899-aabbccddeeff");
            const int t0 = 2345;
            int budget = MirrorJoinBudget.HostFreezeMs;
            var cut = new MirrorJoinBudget();
            check("idle cannot expire", !cut.Expired(long.MaxValue, budget));
            check("release cutoff is finite and explicit", budget == 360000);
#if !X2COOP_PROBES
            check("release setting uses bounded default", MirrorJoinBudget.Setting("joinReadyTimeoutMs", budget) == 360000);
#endif
            cut.Begin(a, 0, true, t0); // SessionHost pre-latches freeze on a fresh accept.
            check("old 60s cutoff no longer drops valid cold load", !cut.Expired(t0 + 60000, budget));
            long coldPath = t0 + MirrorJoinBudget.HostWorldMs + 2 * (MirrorJoinBudget.GuestPhaseMs - 1);
            check("two legal native phase waits fit", !cut.Expired(coldPath, budget));
            check("one ms before cutoff", !cut.Expired(t0 + budget - 1, budget));
            check("exact cutoff expires", cut.Expired(t0 + budget, budget));
            check("large monotonic clock", cut.Expired(long.MaxValue, budget));

            cut.Begin(a, 0, true, t0 + budget - 1);
            check("same frozen peer re-hello retains original deadline", cut.Expired(t0 + budget, budget));
            cut.Begin(a, 0, false, t0 + budget + 10);
            check("legitimate resync after release starts fresh", !cut.Expired(t0 + budget + 11, budget));
            check("elapsed is from fresh cycle", cut.Elapsed(t0 + budget + 11) == 1);
            cut.Begin(b, 0, true, t0 + budget + 50);
            check("reconnect with reused peer slot starts fresh session", cut.Elapsed(t0 + budget + 50) == 0);
            cut.Begin(b, 1, true, t0 + budget + 80);
            check("new peer does not inherit stale timer", cut.Elapsed(t0 + budget + 80) == 0);
            check("earlier clock sample is not a timeout", !cut.Expired(0, budget));
            cut.Reset();
            check("disconnect or teardown disarms", !cut.Expired(long.MaxValue, budget));
            cut.Begin(a, 0, true, 88888);
            check("fresh attempt after teardown can expire exactly once acted upon", cut.Expired(88888 + budget, budget));
            cut.Reset();
            check("post-drop reset prevents second timeout", !cut.Expired(88889 + budget, budget));
        }
    }
}
