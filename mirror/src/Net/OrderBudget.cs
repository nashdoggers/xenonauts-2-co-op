namespace X2Coop.Net
{
    /// <summary>
    /// How many guest orders of one kind the host looks at: a short burst, then two a second.
    /// The rest are dropped unread; an honest guest has one order out at a time and sends it again.
    /// </summary>
    internal sealed class OrderBudget
    {
        internal const float Burst = 5f, PerSecond = 2f;
        private float _left = Burst, _at;

        internal bool Take(float now)
        {
            _left = System.Math.Min(Burst, _left + System.Math.Max(0f, now - _at) * PerSecond);
            _at = now;
            if (_left < 1f) { return false; }
            _left -= 1f;
            return true;
        }
    }
}
