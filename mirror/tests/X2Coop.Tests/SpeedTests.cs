using System;
using System.Collections.Generic;
using Artitas;
using X2Coop.Net;
using X2Coop.Replication;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>Reading a tick ahead must not change what is applied, in which order, or when it may be used.</summary>
    public class SpeedTests
    {
        private static StateDeltaMsg Msg(long seq, bool more, params DeltaOp[] ops)
        {
            return new StateDeltaMsg { Seq = seq, More = more, Ops = ops };
        }

        private static DeltaOp Op(DeltaOpKind kind, int entity)
        {
            return new DeltaOp { Kind = kind, EntityId = entity, ComponentType = "T", Payload = new byte[] { 1 } };
        }

        private static readonly long Later = long.MaxValue;

        [Fact]
        public void ReadsOnlyValues_InOrder_AndHandsEachOutOnce()
        {
            ApplyAhead.Clear();
            StateDeltaMsg a = Msg(1, true, Op(DeltaOpKind.CreateEntity, 7), Op(DeltaOpKind.SetComponent, 7), Op(DeltaOpKind.RemoveComponent, 3));
            StateDeltaMsg b = Msg(2, false, Op(DeltaOpKind.SetComponent, 5));
            var seen = new List<int>();
            IComponent value = new Common.Components.SizeComponent();
            Assert.True(ApplyAhead.Ready(new[] { a, b }, 2, Later, (op, unsettled) =>
            {
                Assert.True(unsettled.Contains(7) && unsettled.Count == 1);
                seen.Add(op.EntityId);
                return op.EntityId == 5 ? value : null;
            }));
            Assert.Equal(new[] { 7, 5 }, seen.ToArray());
            Assert.Null(ApplyAhead.Take(a.Ops, 1)); // left for its turn
            Assert.Same(value, ApplyAhead.Take(b.Ops, 0));
            Assert.Null(ApplyAhead.Take(b.Ops, 0));
            ApplyAhead.Clear();
        }

        [Fact]
        public void GoesOnWhereItStopped_AndNeverReadsAValueTwice()
        {
            ApplyAhead.Clear();
            var ops = new DeltaOp[50];
            for (int i = 0; i < ops.Length; i++) { ops[i] = Op(DeltaOpKind.SetComponent, i); }
            var tick = new[] { Msg(1, false, ops) };
            var seen = new List<int>();
            Func<DeltaOp, HashSet<int>, IComponent> read = (op, u) => { seen.Add(op.EntityId); System.Threading.Thread.Sleep(1); return null; };
            Assert.False(ApplyAhead.Ready(tick, 1, 1, read)); // the time is up already
            int calls = 1;
            while (!ApplyAhead.Ready(tick, 1, System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 200, read)) { Assert.True(++calls < 100); }
            Assert.True(calls > 2, "spread over calls");
            Assert.Equal(50, seen.Count);
            for (int i = 0; i < 50; i++) { Assert.Equal(i, seen[i]); }
            ApplyAhead.Clear();
        }

        [Fact]
        public void AnotherTickAtTheHead_StartsOver()
        {
            ApplyAhead.Clear();
            IComponent value = new Common.Components.SizeComponent();
            StateDeltaMsg old = Msg(1, false, Op(DeltaOpKind.SetComponent, 1)), next = Msg(2, false, Op(DeltaOpKind.SetComponent, 2));
            Assert.True(ApplyAhead.Ready(new[] { old, next }, 1, Later, (op, u) => value));
            int read = 0;
            Assert.True(ApplyAhead.Ready(new[] { next }, 1, Later, (op, u) => { read = op.EntityId; return value; }));
            Assert.Equal(2, read);
            Assert.Null(ApplyAhead.Take(old.Ops, 0)); // belongs to a tick that is gone
            ApplyAhead.Clear();
            Assert.Null(ApplyAhead.Take(next.Ops, 0));
        }

        [Fact]
        public void SwitchedOff_ReadsNothing()
        {
            ApplyAhead.Clear();
            Assert.True(ApplyAhead.Ready(new[] { Msg(1, false, Op(DeltaOpKind.SetComponent, 1)) }, 1, 0, (op, u) => throw new Exception("read")));
        }
    }
}
