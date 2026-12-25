// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using X2Coop.Net;

namespace X2Coop.Orders
{
    /// <summary>
    /// Decides whether an incoming order is looked at at all. No game code here, so it is
    /// tested offline. One per epoch: an order runs at most once, and a repeat of the last
    /// order gets the same answer again without running.
    /// </summary>
    internal sealed class EngineeringGate
    {
        internal const float Burst = 4f, PerSecond = 2f;

        private readonly Guid _epoch;
        private EngineeringOrderMsg _last;
        private EngineeringReceiptMsg _receipt;
        private float _tokens = Burst, _at;
        private bool _busy;

        internal long LastSequence { get { return _last == null ? 0 : _last.Sequence; } }
        internal int Limited { get; private set; }

        internal EngineeringGate(Guid epoch) { _epoch = epoch; }

        /// <summary>
        /// Returns the answer, or null when the order is over the rate limit and gets none
        /// (the guest asks again with the same order). ran: the order reached the game's checks.
        /// </summary>
        internal EngineeringReceiptMsg Handle(EngineeringOrderMsg o, float now,
            Func<EngineeringOrderMsg, EngineeringReceiptMsg> run, out bool ran)
        {
            ran = false;
            if (_at == 0f || now < _at) { _at = now; }
            _tokens = Math.Min(Burst, _tokens + (now - _at) * PerSecond);
            _at = now;
            if (_tokens < 1f || _busy) { Limited++; return null; }
            _tokens -= 1f;

            if (o.Epoch != _epoch) { return Answer(o, EngineeringResult.WrongEpoch); }
            if (_last != null && o.Sequence == _last.Sequence)
            {
                return o.Same(_last) ? _receipt : Answer(o, EngineeringResult.Reused);
            }
            if (o.Sequence != LastSequence + 1) { return Answer(o, EngineeringResult.OutOfOrder); }
            EngineeringReceiptMsg r;
            _busy = true;
            try { r = run(o); }
            catch (Exception) { r = Answer(o, EngineeringResult.Unsure); }
            finally { _busy = false; }
            ran = true;
            if (r.Result == EngineeringResult.NotReady) { return r; } // not used up
            _last = o;
            _receipt = r;
            return r;
        }

        internal static EngineeringReceiptMsg Answer(EngineeringOrderMsg o, EngineeringResult result, string detail = "")
        {
            return new EngineeringReceiptMsg { Epoch = o.Epoch, Sequence = o.Sequence, Result = result, Detail = detail ?? "" };
        }
    }
}
