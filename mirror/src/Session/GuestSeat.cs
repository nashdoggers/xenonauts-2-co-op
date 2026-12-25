// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;

namespace X2Coop.Session
{
    /// <summary>The host's one guest seat: who gets it, and how often its holder may ask for the whole save again.</summary>
    internal static class GuestSeat
    {
        internal enum Answer { Free, SameGuest, Full }

        /// <summary>Only the peer that holds the seat may say Hello again; every other peer is refused while it is held.</summary>
        internal static Answer Ask(int holder, int peer, Guid session)
        {
            if (holder < 0) { return Answer.Free; }
            return peer == holder && session != Guid.Empty ? Answer.SameGuest : Answer.Full;
        }

        /// <summary>
        /// Every join and every full save the guest asks for makes the host stop and serialize its
        /// world, so a peer that keeps asking or rejoining could hold the host's game still.
        /// </summary>
        internal sealed class SaveRequests
        {
            internal const int Max = 6;
            internal const long WindowMs = 60000;
            private readonly Queue<long> _at = new Queue<long>();

            internal bool Allow(long nowMs)
            {
                while (_at.Count > 0 && nowMs - _at.Peek() >= WindowMs) { _at.Dequeue(); }
                if (_at.Count >= Max) { return false; }
                _at.Enqueue(nowMs);
                return true;
            }
        }
    }
}
