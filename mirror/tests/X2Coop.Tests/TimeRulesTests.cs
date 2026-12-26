using X2Coop.Orders;
using Xunit;

namespace X2Coop.Tests
{
    public class TimeRulesTests
    {
        private static void Check(TimeRule rule, PausedBy holds, int speed, TimeAction action, int asked,
            TimeAnswer answer, PausedBy after, int then)
        {
            TimePlan p = TimeRules.Judge(rule, holds, speed, action, asked);
            Assert.Equal(answer, p.Answer);
            Assert.Equal(after, p.Holds);
            Assert.Equal(then, p.Speed);
        }

        [Fact]
        public void DefaultRule_GuestPausesAndSlowsButNeverSpeedsUp()
        {
            const TimeRule r = TimeRule.GuestPauses;
            const PausedBy both = PausedBy.Host | PausedBy.Guest;
            Check(r, PausedBy.None, 3, TimeAction.Pause, 0, TimeAnswer.Done, PausedBy.Guest, 3);
            Check(r, PausedBy.Host, 3, TimeAction.Pause, 0, TimeAnswer.Done, both, 3);
            Check(r, PausedBy.Guest, 3, TimeAction.Resume, 0, TimeAnswer.Done, PausedBy.None, 3);
            Check(r, both, 3, TimeAction.Resume, 0, TimeAnswer.Done, PausedBy.Host, 3);
            Check(r, PausedBy.Host, 3, TimeAction.Resume, 0, TimeAnswer.NotAllowed, PausedBy.Host, 3);
            Check(r, PausedBy.None, 2, TimeAction.Speed, 1, TimeAnswer.Done, PausedBy.None, 1);
            Check(r, PausedBy.None, 2, TimeAction.Speed, 3, TimeAnswer.NotAllowed, PausedBy.None, 2);
            Check(r, PausedBy.Guest, 2, TimeAction.Speed, 2, TimeAnswer.Done, PausedBy.None, 2);
            Check(r, PausedBy.Guest, 2, TimeAction.Speed, 3, TimeAnswer.NotAllowed, PausedBy.Guest, 2);
            Check(r, PausedBy.Host, 2, TimeAction.Speed, 0, TimeAnswer.NotAllowed, PausedBy.Host, 2);
        }

        [Fact]
        public void OtherRules_AllOrNothing()
        {
            Check(TimeRule.Either, PausedBy.Host, 1, TimeAction.Resume, 0, TimeAnswer.Done, PausedBy.None, 1);
            Check(TimeRule.Either, PausedBy.Host, 1, TimeAction.Speed, 3, TimeAnswer.Done, PausedBy.None, 3);
            Check(TimeRule.HostOnly, PausedBy.None, 3, TimeAction.Pause, 0, TimeAnswer.NotAllowed, PausedBy.None, 3);
            Check(TimeRule.HostOnly, PausedBy.None, 3, TimeAction.Speed, 0, TimeAnswer.NotAllowed, PausedBy.None, 3);
        }

        [Fact]
        public void Limit_CutsAFloodAndKeepsOneForAPause()
        {
            var limit = new RequestLimit();
            int ok = 0;
            for (int i = 0; i < 40; i++) { if (limit.Take(100f, false)) { ok++; } }
            Assert.Equal(4, ok);
            Assert.True(limit.Take(100f, true));
            Assert.False(limit.Take(100f, true));
            Assert.False(limit.Take(100.5f, true));
            Assert.True(limit.Take(101f, true));
            for (int s = 101; s < 201; s++) { for (int i = 0; i < 10; i++) { if (limit.Take(s, true)) { ok++; } } }
            Assert.True(ok < 4 + 160, "a long flood gets " + ok);
        }

        [Fact]
        public void WithoutTheGuest_OnlyItsOwnPauseGoes()
        {
            PausedBy both = PausedBy.Host | PausedBy.Guest;
            Assert.Equal(PausedBy.None, TimeRules.WithoutGuest(PausedBy.None, true));
            Assert.Equal(PausedBy.None, TimeRules.WithoutGuest(PausedBy.Guest, true));
            Assert.Equal(PausedBy.Host, TimeRules.WithoutGuest(PausedBy.Host, true));
            Assert.Equal(PausedBy.Host, TimeRules.WithoutGuest(both, true));
            Assert.Equal(PausedBy.None, TimeRules.WithoutGuest(both, false)); // the session is over
        }

        [Fact]
        public void ThePauseLine_NamesSpaceOnlyWhereItLetsTimeGoOn()
        {
            foreach (TimeRule rule in new[] { TimeRule.HostOnly, TimeRule.GuestPauses, TimeRule.Either })
            {
                Assert.Null(TimeRules.PauseText(false, PausedBy.None, rule));
                foreach (PausedBy by in new[] { PausedBy.Host, PausedBy.Guest, PausedBy.Host | PausedBy.Guest })
                {
                    TimePlan plan = TimeRules.Judge(rule, by, 1, TimeAction.Resume, 0);
                    bool goesOn = plan.Answer == TimeAnswer.Done && plan.Holds == PausedBy.None;
                    Assert.True(goesOn == TimeRules.PauseText(false, by, rule).Contains("Space"), rule + " " + by);
                    Assert.True(TimeRules.PauseText(true, by, rule).EndsWith("Pick a speed to go on.", System.StringComparison.Ordinal)); // the host always may
                }
            }
            Assert.True(TimeRules.PauseText(true, PausedBy.Host, TimeRule.Either).StartsWith("Paused by you", System.StringComparison.Ordinal));
            Assert.True(TimeRules.PauseText(true, PausedBy.Guest, TimeRule.Either).StartsWith("Paused by the guest", System.StringComparison.Ordinal));
            Assert.True(TimeRules.PauseText(false, PausedBy.Guest, TimeRule.Either).StartsWith("Paused by you", System.StringComparison.Ordinal));
            Assert.True(TimeRules.PauseText(false, PausedBy.Host, TimeRule.Either).StartsWith("Paused by the host", System.StringComparison.Ordinal));
        }

        [Fact]
        public void BadValuesAreDropped()
        {
            var sid = System.Guid.NewGuid();
            byte[] w = X2Coop.Net.MsgCodec.Encode(new TimeRequestMsg { SessionId = sid, Seq = 1, Action = TimeAction.Speed, Speed = 3 });
            w[w.Length - 1] = 4;
            Assert.False(X2Coop.Net.MsgCodec.TryDecode(w, sid, out _));
            w = X2Coop.Net.MsgCodec.Encode(new TimeStateMsg { SessionId = sid, Rule = (TimeRule)3 });
            Assert.False(X2Coop.Net.MsgCodec.TryDecode(w, sid, out _));
        }
    }
}
