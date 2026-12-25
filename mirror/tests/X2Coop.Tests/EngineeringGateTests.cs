using System;
using Xunit;
using X2Coop.Net;
using X2Coop.Orders;

namespace X2Coop.Tests
{
    /// <summary>Guest workshop orders: an order runs at most once, whatever arrives.</summary>
    public class EngineeringGateTests
    {
        private static readonly Guid Epoch = new Guid("00000000-0000-0000-0000-0000000000a1");
        private readonly EngineeringGate _gate = new EngineeringGate(Epoch);
        private int _runs;

        private static EngineeringOrderMsg Order(long seq, int units = 1)
        {
            return new EngineeringOrderMsg
            {
                Epoch = Epoch, Sequence = seq, Action = EngineeringAction.Add, Base = 1, Revision = 2, Target = 3, Units = units,
            };
        }

        private EngineeringReceiptMsg Handle(EngineeringOrderMsg o, float now, EngineeringResult result = EngineeringResult.Applied)
        {
            bool ran;
            return _gate.Handle(o, now, x =>
            {
                _runs++;
                EngineeringReceiptMsg r = EngineeringGate.Answer(x, result);
                r.Spent = _runs * 100;
                return r;
            }, out ran);
        }

        [Fact]
        public void Repeat_GetsTheSameAnswer_AndRunsOnce()
        {
            EngineeringReceiptMsg a = Handle(Order(1), 10f), b = Handle(Order(1), 20f), c = Handle(Order(1), 30f);
            Assert.Equal(1, _runs);
            Assert.Equal(EngineeringResult.Applied, b.Result);
            Assert.Equal(100, b.Spent);
            Assert.True(ReferenceEquals(a, b) && ReferenceEquals(b, c));
        }

        [Fact]
        public void UsedSequence_WithAnotherOrder_IsRefused()
        {
            Handle(Order(1), 10f);
            Assert.Equal(EngineeringResult.Reused, Handle(Order(1, 9), 20f).Result);
            Assert.Equal(1, _runs);
            Assert.Equal(100, Handle(Order(1), 30f).Spent);
        }

        [Fact]
        public void SkippedOldAndForeignOrders_DoNotRun()
        {
            Assert.Equal(EngineeringResult.OutOfOrder, Handle(Order(2), 10f).Result);
            Handle(Order(1), 20f);
            Handle(Order(2), 30f);
            Assert.Equal(EngineeringResult.OutOfOrder, Handle(Order(1), 40f).Result);
            EngineeringOrderMsg foreign = Order(3);
            foreign.Epoch = Guid.NewGuid();
            Assert.Equal(EngineeringResult.WrongEpoch, Handle(foreign, 50f).Result);
            Assert.Equal(2, _runs);
        }

        [Fact]
        public void NotReady_DoesNotUseUpTheSequence()
        {
            Handle(Order(1), 10f, EngineeringResult.NotReady);
            Assert.Equal(0L, _gate.LastSequence);
            Assert.Equal(EngineeringResult.Applied, Handle(Order(1, 5), 20f).Result);
            Assert.Equal(1L, _gate.LastSequence);
        }

        [Fact]
        public void RefusedOrder_IsNotTriedAgainByARepeat()
        {
            Handle(Order(1), 10f, EngineeringResult.Refused);
            Assert.Equal(EngineeringResult.Refused, Handle(Order(1), 20f).Result);
            Assert.Equal(1, _runs);
        }

        [Fact]
        public void Flood_IsLimited_ThenRecovers()
        {
            int answered = 0;
            for (int i = 1; i <= 50; i++) { if (Handle(Order(i), 10f) != null) { answered++; } }
            Assert.Equal((int)EngineeringGate.Burst, answered);
            Assert.Equal((int)EngineeringGate.Burst, _runs);
            Assert.Equal(46, _gate.Limited);
            Assert.NotNull(Handle(Order(_gate.LastSequence + 1), 11f));
        }

        [Fact]
        public void ThrowingRun_IsUnsure_AndNotRepeated()
        {
            bool ran;
            Func<EngineeringOrderMsg, EngineeringReceiptMsg> bad = x => { _runs++; throw new InvalidOperationException(); };
            Assert.Equal(EngineeringResult.Unsure, _gate.Handle(Order(1), 10f, bad, out ran).Result);
            Assert.Equal(EngineeringResult.Unsure, _gate.Handle(Order(1), 20f, bad, out ran).Result);
            Assert.Equal(1, _runs);
        }

        [Fact]
        public void View_WithWrongLengths_IsNotEncoded()
        {
            Log.Clear();
            var v = new EngineeringViewMsg
            {
                SessionId = Epoch, Items = new EngineeringItem[2],
                Bases = new[] { new EngineeringBase { Can = new byte[1] } },
            };
            Assert.Null(MsgCodec.Encode(v));
            Log.Clear();
        }
    }
}
