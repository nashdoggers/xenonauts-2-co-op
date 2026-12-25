// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using Xunit;
using X2Coop.Session;

namespace X2Coop.Tests
{
    public class RejoinTests
    {
        private static readonly Guid A = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        private static readonly Guid B = new Guid("10112233-4455-6677-8899-aabbccddeeff");

        [Fact]
        public void Plan_CountsDownThenTriesOnce()
        {
            var p = new RejoinPlan();
            Assert.False(p.Busy);
            Assert.True(p.Fail(RejoinPlan.Goal.Return, RejoinPlan.Step.Dial, "lost", 1000));
            Assert.True(p.Shown);
            Assert.Equal(1, p.SecondsLeft(1000));
            Assert.Equal(RejoinPlan.Step.None, p.TakeDue(1999));
            Assert.Equal(RejoinPlan.Step.Dial, p.TakeDue(2000));
            Assert.Equal(1, p.Tries);
            Assert.Equal(RejoinPlan.Step.None, p.TakeDue(9999)); // the dial is running
            Assert.True(p.Shown);
        }

        [Fact]
        public void Plan_DelayGrowsToFiveSeconds()
        {
            var p = new RejoinPlan();
            long now = 0;
            foreach (int want in new[] { 1, 2, 3, 4, 5, 5, 5 })
            {
                p.Fail(RejoinPlan.Goal.FindHost, RejoinPlan.Step.Dial, "x", now);
                Assert.Equal(want, p.SecondsLeft(now));
                now += want * 1000;
                Assert.Equal(RejoinPlan.Step.Dial, p.TakeDue(now));
            }
        }

        [Fact]
        public void Plan_IsBounded_EvenWhenEveryJoinIsAcceptedAndLostAgain()
        {
            var p = new RejoinPlan();
            long now = 0;
            int tries = 0;
            while (p.Fail(RejoinPlan.Goal.Return, RejoinPlan.Step.Dial, "x", now))
            {
                now += 10000;
                Assert.Equal(RejoinPlan.Step.Dial, p.TakeDue(now));
                p.Accepted();
                Assert.False(p.Shown);
                Assert.True(p.Busy);
                Assert.True(++tries <= RejoinPlan.MaxTries);
            }
            Assert.Equal(RejoinPlan.MaxTries, tries);
            Assert.False(p.Busy);
        }

        [Fact]
        public void Plan_HostInABattle_IsAskedUntilItIsBack()
        {
            var p = new RejoinPlan();
            long now = 0;
            for (int i = 0; i < RejoinPlan.MaxTries * 5; i++)
            {
                p.HostIsAway();
                Assert.True(p.Fail(RejoinPlan.Goal.FindHost, RejoinPlan.Step.Hello, "x", now));
                now += i < RejoinPlan.EarlyTries ? RejoinPlan.HelloDelayMs : RejoinPlan.LateHelloDelayMs;
                Assert.Equal(RejoinPlan.Step.None, p.TakeDue(now - 1));
                Assert.Equal(RejoinPlan.Step.Hello, p.TakeDue(now));
            }
        }

        [Fact]
        public void Plan_FullJoinRefillsTheTries()
        {
            var p = new RejoinPlan();
            p.Fail(RejoinPlan.Goal.Return, RejoinPlan.Step.Dial, "x", 0);
            p.TakeDue(5000);
            p.Accepted();
            p.Clear();
            p.Fail(RejoinPlan.Goal.Return, RejoinPlan.Step.Dial, "x", 6000);
            Assert.Equal(0, p.Tries);
        }

        [Fact]
        public void Plan_LosingTheHostOutranksLookingForIt_AndSticks()
        {
            var p = new RejoinPlan();
            p.Fail(RejoinPlan.Goal.FindHost, RejoinPlan.Step.Dial, "x", 0);
            Assert.Equal(RejoinPlan.Goal.FindHost, p.Current);
            p.Fail(RejoinPlan.Goal.Return, RejoinPlan.Step.Dial, "x", 0);
            p.Fail(RejoinPlan.Goal.FindHost, RejoinPlan.Step.Hello, "x", 0);
            Assert.Equal(RejoinPlan.Goal.Return, p.Current);
        }

        [Fact]
        public void Plan_OnlyUnchosenLossesAreRetried()
        {
            foreach (string s in new[] { "Timeout", "ConnectionFailed", "HostUnreachable", "NetworkUnreachable" })
            {
                Assert.True(RejoinPlan.WorthRetrying(s));
            }
            foreach (string s in new[] { "RemoteConnectionClose", "DisconnectPeerCalled", "ConnectionRejected", "UnknownHost", null })
            {
                Assert.False(RejoinPlan.WorthRetrying(s));
            }
        }

        [Fact]
        public void Plan_ClosesWithoutANoticeGetThreeTries_UntilAFullJoin()
        {
            var p = new RejoinPlan();
            for (int i = 0; i < RejoinPlan.MaxCloses; i++)
            {
                Assert.True(p.ClosedMidSession());
                p.Fail(RejoinPlan.Goal.Return, RejoinPlan.Step.Dial, "x", 0);
                p.TakeDue(60000);
                p.Accepted();
            }
            Assert.False(p.ClosedMidSession());
            p.Clear();
            Assert.True(p.ClosedMidSession());
        }

        [Fact]
        public void Seat_OnlyTheSameTokenGetsItBack()
        {
            Seat.Free();
            Seat.Note(0, A);
            Assert.False(Seat.Owns(0)); // nobody seated yet
            Seat.Take(0);
            Seat.Note(1, B);
            Assert.False(Seat.Owns(1));
            Assert.False(Seat.Owns(2)); // no claim at all
            Seat.Note(1, A);
            Assert.True(Seat.Owns(1));
            Seat.Forget(1); // peer ids are reused
            Assert.False(Seat.Owns(1));
            Seat.Free();
            Assert.False(Seat.Owns(0));
        }

        [Fact]
        public void Seat_GuestWithoutATokenCannotBeEvicted()
        {
            Seat.Forget(5);
            Seat.Take(5);
            Seat.Note(6, Guid.Empty);
            Assert.False(Seat.Owns(6));
            Seat.Forget(6);
        }
    }
}
