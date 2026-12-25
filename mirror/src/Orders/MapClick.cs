// Chungus integration: Nash Doggers. Not part of the upstream mod.
namespace X2Coop.Orders
{
    /// <summary>
    /// Tells a click on the map from a click on a window and from dragging the map. Both ends of
    /// the click count: pressed on a window and let go over the map is not a place on the map.
    /// No game types, so the offline tests run it.
    /// </summary>
    internal sealed class MapClick
    {
        private const float MaxMove = 6f; // pixels
        private bool _held;
        private float _x, _y;

        public void Down(float x, float y, bool onWindow)
        {
            _held = !onWindow;
            _x = x;
            _y = y;
        }

        /// <summary>True when this release ends a click on the map.</summary>
        public bool Up(float x, float y, bool onWindow)
        {
            bool click = _held && !onWindow && (x - _x) * (x - _x) + (y - _y) * (y - _y) <= MaxMove * MaxMove;
            _held = false;
            return click;
        }

        /// <summary>A press from before now does not count.</summary>
        public void Forget() { _held = false; }
    }
}
