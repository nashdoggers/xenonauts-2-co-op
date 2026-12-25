// Chungus integration: Nash Doggers. Not part of the upstream mod.
namespace X2Coop.Orders
{
    /// <summary>
    /// When the guest's building grid has to ask the host where the chosen building fits: for
    /// another base or building, after the base or the money changed, and again when no answer
    /// came. The host drops a question while it is busy or asked too fast, and what is not
    /// affordable fits nowhere. No game types, so the offline tests run it.
    /// </summary>
    internal sealed class CellQuestion
    {
        internal const float AskAgainAfter = 2f;

        private bool _asked;
        private int _base, _type;
        private long _revision, _funds;
        private float _at;

        /// <summary><paramref name="answeredAt"/>: when an answer for this base and building last came.</summary>
        public bool Due(int baseKey, int typeKey, long revision, long funds, float answeredAt, float now)
        {
            bool same = _asked && baseKey == _base && typeKey == _type && revision == _revision && funds == _funds;
            if (same && (answeredAt >= _at || now - _at < AskAgainAfter)) { return false; }
            _asked = true;
            _base = baseKey;
            _type = typeKey;
            _revision = revision;
            _funds = funds;
            _at = now;
            return true;
        }
    }
}
