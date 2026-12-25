using Chungus.Coop.Game.StrategyCommands.GuestResearch;
using X2Coop.Net;

namespace X2Coop.Research
{
    /// <summary>
    /// The guest's half of an order. No game types, so it is tested offline. One order at a
    /// time: it is sent again unchanged while nobody answers, and the next one has to wait for
    /// a list that already includes this one's result.
    /// </summary>
    internal sealed class ResearchGuest
    {
        internal const float RetrySeconds = 3f;
        internal const int MaxSends = 4;

        private Request _pending;
        private bool _listIsOld;
        private float _sendAt;
        private int _sends;

        internal ResearchViewMsg View { get; private set; }
        internal string Text { get; private set; }

        internal void Say(string text) { Text = text; }

        /// <summary>From the click until the host's list shows what became of it.</summary>
        internal bool Waiting { get { return _pending.Sequence != 0 || _listIsOld; } }

        internal void OnView(ResearchViewMsg v)
        {
            bool sameEpoch = View != null && View.Epoch == v.Epoch;
            if (sameEpoch && (v.Revision < View.Revision || v.LastSequence < View.LastSequence)) { return; }
            View = v;
            _listIsOld = false;
            if (_pending.Sequence == 0) { return; }
            // Never carry an order into another epoch. In the same one, a list that counts our
            // order means its answer was lost: the list itself says what happened.
            if (sameEpoch && v.LastSequence < _pending.Sequence) { return; }
            Text = v.Active == _pending.Target ? Done : Changed;
            _pending = default(Request);
        }

        internal bool OnReceipt(Receipt r)
        {
            if (_pending.Sequence == 0 || r.Epoch != _pending.Epoch || r.Sequence != _pending.Sequence) { return false; }
            _pending = default(Request);
            _listIsOld = true; // the host sends a fresh list after every answer
            Text = Explain(r.Code);
            return true;
        }

        /// <summary>Make the order for this project. False when it may not be sent now.</summary>
        internal bool TryOrder(int key, float now, out Request r)
        {
            r = default(Request);
            ResearchViewMsg v = View;
            if (v == null || Waiting || key == v.Active || System.Array.IndexOf(v.Keys, key) < 0) { return false; }
            r = new Request
            {
                Action = v.Active == 0 ? ActionKind.Start : ActionKind.Change, Epoch = v.Epoch,
                Sequence = v.LastSequence + 1, Revision = v.Revision, ExpectedActive = v.Active, Target = key,
            };
            _pending = r;
            _sends = 1;
            _sendAt = now + RetrySeconds;
            Text = "Asking the host...";
            return true;
        }

        /// <summary>True when the unanswered order should go out again, byte for byte the same.</summary>
        internal bool TryResend(float now, out Request r)
        {
            r = _pending;
            if (_pending.Sequence == 0 || now < _sendAt) { return false; }
            if (_sends >= MaxSends)
            {
                // If the host did take it, the next order collides, is refused and brings a fresh list.
                _pending = default(Request);
                Text = "The host did not answer. Try again.";
                return false;
            }
            _sends++;
            _sendAt = now + RetrySeconds;
            return true;
        }

        private const string Done = "Research started.";
        private const string Changed = "The list has changed. Check it and try again.";

        private static string Explain(Decision code)
        {
            switch (code)
            {
                case Decision.Applied: return Done;
                case Decision.StaleRevision:
                case Decision.ActiveChanged:
                case Decision.WrongSession:
                case Decision.OutOfOrder:
                case Decision.SequenceCollision: return Changed;
                case Decision.Forbidden: return "The host has switched this off.";
                case Decision.NotReady: return "The host's game is busy. Try again.";
                case Decision.Unavailable:
                case Decision.NativeRejected: return "That project cannot be started now.";
                case Decision.NotCancellable: return "The current project cannot be cancelled.";
                default: return "The host's game refused (" + code + ").";
            }
        }
    }
}
