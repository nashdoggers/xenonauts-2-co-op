// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System.Diagnostics;
using X2Coop.Mirror;
using X2Coop.Net;

namespace X2Coop.Session
{
    /// <summary>
    /// Host: decides whether the clock may stay held for a joining guest. A crashed guest is only
    /// dropped after the 30 s network timeout, and a hung one much later, but the host's time runs
    /// again long before that. The join itself stays open: changes keep collecting in the join
    /// buffer, so a guest that comes back in time carries on as if nothing happened.
    /// </summary>
    internal static class GuestPulse
    {
        internal const int QuietMs = 5000;  // nothing from the guest's PC; it normally pings every second
        internal const int StuckMs = 30000; // its network answers but its game does not; loads block 3 s or so

        private static readonly Stopwatch _sinceAnswer = new Stopwatch();

        /// <summary>The joining guest stopped answering: ClockFreeze lets time run.</summary>
        internal static bool Lost { get; private set; }

        /// <summary>The guest's main thread answered a ping.</summary>
        internal static void NoteAnswer() { _sinceAnswer.Restart(); }

        internal static void Reset()
        {
            _sinceAnswer.Reset();
            Lost = false;
        }

        internal static void Tick(NetTransport t, int peerId)
        {
            if (peerId < 0 || !MirrorState.HostJoinFreeze) { Lost = false; return; }
            if (!_sinceAnswer.IsRunning) { _sinceAnswer.Restart(); }
            int quiet = t.SilenceMs(peerId);
            bool lost = quiet >= QuietMs || _sinceAnswer.ElapsedMilliseconds >= StuckMs;
            if (lost == Lost) { return; }
            Lost = lost;
            Log.Info("join-freeze: guest " + (lost
                ? "stopped answering (network " + quiet + "ms, game " + _sinceAnswer.ElapsedMilliseconds
                    + "ms) - host clock runs, changes are buffered"
                : "answers again - host clock held"));
        }
    }
}
