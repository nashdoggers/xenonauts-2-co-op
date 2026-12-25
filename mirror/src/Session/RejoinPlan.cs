// Chungus integration: Nash Doggers. Not part of the upstream mod.
namespace X2Coop.Session
{
    /// <summary>
    /// When the guest tries again after a join that found no host, or after losing one.
    /// Game-free: the caller supplies the clock, so the tests need no waiting.
    /// </summary>
    internal sealed class RejoinPlan
    {
        internal enum Goal : byte { None = 0, FindHost = 1, Return = 2 }
        internal enum Step : byte { None = 0, Dial = 1, Hello = 2 }
        private enum Phase : byte { Off = 0, Waiting = 1, Trying = 2, Settling = 3 }

        internal const int MaxTries = 60;         // about 10 minutes when nothing answers
        internal const int HelloDelayMs = 3000;   // connected, but the host said "not now"
        internal const int LateHelloDelayMs = 15000; // after 20 tries: it may be in a battle
        internal const int EarlyTries = 20;
        internal const int MaxDialDelayMs = 5000; // each dial itself takes up to 5 s more
        internal const int MaxCloses = 3;

        private Phase _phase;
        private Step _next;
        private long _dueMs;
        private int _closes;

        internal Goal Current { get; private set; }
        internal int Tries { get; private set; }
        internal string Why { get; private set; }

        internal bool Busy { get { return _phase != Phase.Off; } }

        /// <summary>A countdown or a try is running. False while an accepted join loads.</summary>
        internal bool Shown { get { return _phase == Phase.Waiting || _phase == Phase.Trying; } }

        internal bool Waiting { get { return _phase == Phase.Waiting; } }

        /// <summary>
        /// Losses nobody chose. A close by us is a decision, and a refused key or a bad address will
        /// not fix itself. For a close by the host see <see cref="ClosedMidSession"/>.
        /// </summary>
        internal static bool WorthRetrying(string reason)
        {
            return reason == "Timeout" || reason == "ConnectionFailed"
                || reason == "HostUnreachable" || reason == "NetworkUnreachable";
        }

        /// <summary>
        /// The host's PC closed a running session without the HostEnded notice that a host who stops
        /// or quits sends first. That is a host that crashed and is up again (its new process does
        /// not know us), or one that gave up on our load. Worth a few tries, not sixty.
        /// </summary>
        internal bool ClosedMidSession() { return ++_closes <= MaxCloses; }

        /// <summary>
        /// A try failed or a session was lost: schedule the next try. False when the tries are used
        /// up. Being accepted does not refill them, only <see cref="Clear"/> after a full join does,
        /// so a guest that keeps losing the host mid-load still stops.
        /// </summary>
        internal bool Fail(Goal goal, Step next, string why, long nowMs)
        {
            if (!Busy) { Current = goal; Tries = 0; }
            else if (goal == Goal.Return) { Current = goal; }
            if (Tries >= MaxTries) { Clear(); return false; }
            Why = why;
            _next = next;
            _dueMs = nowMs + (next == Step.Hello ? (Tries < EarlyTries ? HelloDelayMs : LateHelloDelayMs)
                : System.Math.Min(1000 * (Tries + 1), MaxDialDelayMs));
            _phase = Phase.Waiting;
            return true;
        }

        /// <summary>
        /// The host answered that it has no map right now. A battle can last an hour, and a host that
        /// answers is not lost, so these tries never run out. They do become rarer.
        /// </summary>
        internal void HostIsAway() { Tries = System.Math.Min(Tries, EarlyTries); }

        /// <summary>The step to take now, once per countdown.</summary>
        internal Step TakeDue(long nowMs)
        {
            if (_phase != Phase.Waiting || nowMs < _dueMs) { return Step.None; }
            Tries++;
            _phase = Phase.Trying;
            return _next;
        }

        internal int SecondsLeft(long nowMs)
        {
            return nowMs >= _dueMs ? 0 : (int)((_dueMs - nowMs + 999) / 1000);
        }

        internal void Accepted() { if (Busy) { _phase = Phase.Settling; } }

        internal void Clear()
        {
            _phase = Phase.Off;
            _next = Step.None;
            Current = Goal.None;
            Tries = 0;
            _closes = 0;
            Why = null;
        }
    }
}
