using System;
using Chungus.Coop.Game.StrategyCommands.GuestResearch;
using X2Coop.Net;
using X2Coop.Research;
using Xunit;

namespace X2Coop.Tests
{
    public class ResearchGuestTests
    {
        private static readonly Guid Epoch = new Guid("00112233-4455-6677-8899-aabbccddeeff");

        private static ResearchViewMsg View(long revision, long used, int active, Guid? epoch = null)
        {
            return new ResearchViewMsg
            {
                Epoch = epoch ?? Epoch, Revision = revision, LastSequence = used, Active = active,
                Keys = new[] { 1, 2, 3 }, Names = new[] { "A", "B", "C" },
            };
        }

        private static Receipt Answer(Request r, Decision code)
        {
            return new Receipt { Epoch = r.Epoch, Sequence = r.Sequence, Code = code, Revision = r.Revision + 1 };
        }

        private static ResearchGuest Ordered(out Request r)
        {
            var g = new ResearchGuest();
            g.OnView(View(5, 0, 1));
            Assert.True(g.TryOrder(2, 0f, out r));
            return g;
        }

        [Fact]
        public void NextOrderWaitsForTheListAfterTheAnswer()
        {
            Request first, next;
            var g = Ordered(out first);
            Assert.True(g.OnReceipt(Answer(first, Decision.Applied)));
            Assert.True(g.Waiting);
            Assert.False(g.TryOrder(3, 1f, out next)); // would reuse sequence 1
            g.OnView(View(7, 1, 2));
            Assert.False(g.Waiting);
            Assert.True(g.TryOrder(3, 1f, out next));
            Assert.Equal(2L, next.Sequence);
            Assert.Equal(7L, next.Revision);
            Assert.Equal(2, next.ExpectedActive);
        }

        [Fact]
        public void LostAnswerIsReadFromTheList()
        {
            Request r;
            var g = Ordered(out r);
            g.OnView(View(6, 0, 1)); // a list from before the order arrived
            Assert.True(g.Waiting);
            g.OnView(View(7, 1, 2));
            Assert.False(g.Waiting);
            Assert.False(g.OnReceipt(Answer(r, Decision.Applied)));
            Assert.False(g.Waiting);
        }

        [Fact]
        public void UnansweredOrderIsSentAgainUnchangedThenGivenUp()
        {
            Request r, again;
            var g = Ordered(out r);
            Assert.False(g.TryResend(1f, out again));
            float now = 0f;
            for (int i = 1; i < ResearchGuest.MaxSends; i++)
            {
                now += ResearchGuest.RetrySeconds;
                Assert.True(g.TryResend(now, out again));
                Assert.Equal(Wire.Encode(r), Wire.Encode(again));
            }
            Assert.False(g.TryResend(now + ResearchGuest.RetrySeconds, out again));
            Assert.False(g.Waiting);
        }

        [Fact]
        public void NewEpochDropsTheOrder()
        {
            Request r, again;
            var g = Ordered(out r);
            g.OnView(View(1, 0, 1, Guid.NewGuid()));
            Assert.False(g.Waiting);
            Assert.False(g.TryResend(100f, out again));
        }

        [Fact]
        public void OlderListsAndUnknownProjectsAreIgnored()
        {
            Request r;
            var g = new ResearchGuest();
            Assert.False(g.TryOrder(1, 0f, out r));
            g.OnView(View(5, 3, 1));
            g.OnView(View(4, 3, 2));
            g.OnView(View(6, 2, 2));
            Assert.Equal(1, g.View.Active);
            Assert.False(g.TryOrder(1, 0f, out r)); // already active
            Assert.False(g.TryOrder(9, 0f, out r));
        }

        [Fact]
        public void OrdersAreLimited()
        {
            var b = new OrderBudget();
            int taken = 0;
            for (int i = 0; i < 100; i++) { if (b.Take(10f)) { taken++; } }
            Assert.Equal(5, taken);
            Assert.False(b.Take(10.4f));
            Assert.True(b.Take(10.5f));
            for (int i = 0; i < 100; i++) { if (b.Take(1000f)) { taken++; } }
            Assert.Equal(10, taken);
        }
    }
}
