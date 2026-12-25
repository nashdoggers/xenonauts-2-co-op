// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;

namespace X2Coop.Session
{
    /// <summary>
    /// Host: remembers which random token holds the guest seat, so the same guest can take it back
    /// without waiting for its dead connection to time out. Game-free. Addresses play no part.
    /// </summary>
    internal static class Seat
    {
        private static readonly Dictionary<int, Guid> _claims = new Dictionary<int, Guid>();
        private static Guid _holder;

        /// <summary>A connected peer told us its token.</summary>
        internal static void Note(int peerId, Guid token) { _claims[peerId] = token; }

        /// <summary>A peer connected or left. Peer ids are reused, so its old claim must go.</summary>
        internal static void Forget(int peerId) { _claims.Remove(peerId); }

        /// <summary>True when this peer sent the token of the guest who has the seat.</summary>
        internal static bool Owns(int peerId)
        {
            Guid claim;
            return _holder != Guid.Empty && _claims.TryGetValue(peerId, out claim) && claim == _holder;
        }

        /// <summary>This peer was accepted. Without a claim the seat cannot be reclaimed.</summary>
        internal static void Take(int peerId)
        {
            Guid claim;
            _holder = _claims.TryGetValue(peerId, out claim) ? claim : Guid.Empty;
        }

        internal static void Free() { _holder = Guid.Empty; }
    }
}
