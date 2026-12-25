using System;
using System.Threading;

namespace Chungus.Coop.Game.StrategyCommands.GuestResearch
{
    // The adapter resolves the opaque target against one shared queue.
    // No base, player identity, native ID or game object comes from the payload.
    public struct View
    {
        public long Revision;
        public int Active;
        public bool Ready, Permitted, Known, Available;
    }

    public interface IResearchAuthority
    {
        View Inspect(int target);
        // Recheck epoch, revision, active and eligibility. Return Applied only
        // after readback. An enqueue followed by a failed reorder is Indeterminate.
        // Rejections guarantee no mutation. Otherwise return Indeterminate.
        Decision TryTransition(Request request, out long confirmedRevision);
    }

    // One instance per world and trusted guest binding. Keep across reconnect
    // to the same authenticated seat. Discard on world or seat replacement.
    public sealed class ResearchHost
    {
        readonly int thread = Thread.CurrentThread.ManagedThreadId;
        readonly IResearchAuthority authority;
        readonly Guid epoch;
        Request last;
        Receipt receipt;
        bool busy, uncertain;
        public long LastSequence { get { return last.Sequence; } }

        public ResearchHost(Guid epoch, IResearchAuthority authority)
        {
            if (epoch == Guid.Empty || authority == null) throw new ArgumentException();
            this.epoch = epoch;
            this.authority = authority;
        }

        static Receipt Reply(Request r, Decision code, long revision = 0)
        {
            return new Receipt { Epoch = r.Epoch, Sequence = r.Sequence, Code = code, Revision = revision };
        }

        // Transport entry point. Untrusted or malformed traffic never gets a reply.
        public bool TryHandle(bool trustedGuest, byte[] packet, out byte[] response)
        {
            response = null;
            Request request;
            if (!trustedGuest || !Wire.TryRequest(packet, out request)) return false;
            var result = Submit(trustedGuest, request);
            if (result.Code == Decision.WrongPeer || result.Code == Decision.InvalidOrder) return false;
            response = Wire.Encode(result);
            return true;
        }

        // trustedGuest is supplied by the host connection manager, never decoded.
        public Receipt Submit(bool trustedGuest, Request r)
        {
            if (Thread.CurrentThread.ManagedThreadId != thread) return Reply(r, Decision.WrongThread);
            if (!trustedGuest) return Reply(r, Decision.WrongPeer);
            if (!r.Valid()) return Reply(r, Decision.InvalidOrder);
            if (r.Epoch != epoch) return Reply(r, Decision.WrongSession);
            if (busy) return Reply(r, Decision.Busy);
            if (r.Sequence == last.Sequence)
                return r.Equals(last) ? receipt : Reply(r, Decision.SequenceCollision);
            if (uncertain) return Reply(r, Decision.Indeterminate);
            if (last.Sequence == long.MaxValue || r.Sequence != last.Sequence + 1)
                return Reply(r, Decision.OutOfOrder);
            busy = true;
            try
            {
                receipt = Evaluate(r);
                last = r;
                uncertain = receipt.Code == Decision.Indeterminate;
                return receipt;
            }
            finally { busy = false; }
        }

        Receipt Evaluate(Request r)
        {
            View v;
            try { v = authority.Inspect(r.Target); }
            catch (Exception) { return Reply(r, Decision.NotReady); }
            if (!v.Ready || v.Revision <= 0 || v.Active < 0) return Reply(r, Decision.NotReady);
            if (!v.Permitted) return Reply(r, Decision.Forbidden);
            if (r.Revision != v.Revision) return Reply(r, Decision.StaleRevision, v.Revision);
            if (r.ExpectedActive != v.Active) return Reply(r, Decision.ActiveChanged, v.Revision);
            if (v.Active == r.Target) return Reply(r, Decision.NoChange, v.Revision);
            if (!v.Known) return Reply(r, Decision.UnknownProject, v.Revision);
            if (!v.Available) return Reply(r, Decision.Unavailable, v.Revision);
            try
            {
                long rev;
                var code = authority.TryTransition(r, out rev);
                if (code == Decision.Applied && rev > v.Revision) return Reply(r, code, rev);
                if (code == Decision.NotReady || code == Decision.NativeRejected || code == Decision.NativeWarning ||
                    code == Decision.StaleRevision || code == Decision.ActiveChanged ||
                    code == Decision.Forbidden || code == Decision.Unavailable || code == Decision.NotCancellable)
                    return Reply(r, code, rev >= v.Revision ? rev : 0);
            }
            catch (Exception) { /* A write may already have happened. Never retry it blindly. */ }
            return Reply(r, Decision.Indeterminate);
        }
    }
}
