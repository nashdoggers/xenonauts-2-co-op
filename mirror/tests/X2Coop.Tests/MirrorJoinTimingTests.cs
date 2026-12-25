using Xunit;

namespace X2Coop.Tests
{
    public class MirrorJoinTimingTests
    {
        [Fact]
        public void BoundedNativeJoinTiming() { TimingCases.Run((name, ok) => Assert.True(ok, name)); }
    }
}
