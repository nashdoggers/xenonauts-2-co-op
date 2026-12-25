using X2Coop.Orders;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>When the guest's building grid asks the host again.</summary>
    public class CellQuestionTests
    {
        private const float Never = float.NegativeInfinity;

        [Fact]
        public void OneQuestionPerAnswer()
        {
            var q = new CellQuestion();
            Assert.True(q.Due(1, 2, 7, 500, Never, 10f));
            Assert.False(q.Due(1, 2, 7, 500, Never, 10.1f)); // the panel is drawn several times a frame
            Assert.False(q.Due(1, 2, 7, 500, 10.2f, 99f));   // answered
        }

        [Fact]
        public void MoneyBaseAndBuildingChangesAskAnew()
        {
            var q = new CellQuestion();
            q.Due(1, 2, 7, 500, Never, 10f);
            Assert.True(q.Due(1, 2, 7, 900000, 10.2f, 11f)); // same list, more money
            Assert.True(q.Due(1, 3, 7, 900000, Never, 12f));
            Assert.True(q.Due(4, 3, 7, 900000, Never, 13f));
            Assert.True(q.Due(4, 3, 8, 900000, 13.1f, 14f));
        }

        [Fact]
        public void ADroppedQuestionIsRepeated()
        {
            var q = new CellQuestion();
            q.Due(1, 2, 7, 500, Never, 10f);
            Assert.False(q.Due(1, 2, 7, 500, 9f, 11.9f)); // that answer was to an earlier question
            Assert.True(q.Due(1, 2, 7, 500, 9f, 12f));
            Assert.False(q.Due(1, 2, 7, 500, 9f, 13f));
            Assert.False(q.Due(1, 2, 7, 500, 13.5f, 20f));
        }
    }
}
