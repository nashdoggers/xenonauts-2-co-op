using X2Coop.Orders;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>"Send to a place I click on the map": what counts as such a click.</summary>
    public class MapClickTests
    {
        [Fact]
        public void PressAndReleaseOnTheMapCounts()
        {
            var c = new MapClick();
            c.Down(100, 200, false);
            Assert.True(c.Up(103, 198, false));
            Assert.False(c.Up(103, 198, false)); // once
        }

        [Fact]
        public void AnythingThatTouchesAWindowDoesNot()
        {
            var c = new MapClick();
            c.Down(100, 200, true); // a second aircraft ticked in the panel
            Assert.False(c.Up(100, 200, true));
            c.Down(100, 200, true); // pressed on the panel, let go beside it
            Assert.False(c.Up(100, 200, false));
            c.Down(100, 200, false);
            Assert.False(c.Up(100, 200, true));
        }

        [Fact]
        public void DraggingTheMapDoesNot()
        {
            var c = new MapClick();
            c.Down(100, 200, false);
            Assert.False(c.Up(100, 207, false));
        }

        [Fact]
        public void TheClickThatStartedPickingDoesNot()
        {
            var c = new MapClick();
            Assert.False(c.Up(100, 200, false)); // only its release is seen
            c.Down(100, 200, false);
            c.Forget();
            Assert.False(c.Up(100, 200, false));
        }
    }
}
