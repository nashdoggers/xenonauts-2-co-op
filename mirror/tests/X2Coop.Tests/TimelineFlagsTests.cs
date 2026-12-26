// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Linq;
using Xunit;
using X2Coop.Net;
using X2Coop.Replication;

namespace X2Coop.Tests
{
    /// <summary>When the campaign's timeline may go as flags, and that flags never land on another list.</summary>
    public class TimelineFlagsTests
    {
        private const ulong Print = 0xF123456789ABCDE0UL;
        private static readonly Guid Sid = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");

        private static bool[] Some(int n) { return Enumerable.Range(0, n).Select(i => i % 3 != 0).ToArray(); }

        [Fact]
        public void Flags_ComeBackAsTheyWere_ForAnyLength()
        {
            foreach (int n in new[] { 0, 1, 7, 8, 9, 50, 202, 256, 1000, TimelineFlags.MaxSteps })
            {
                foreach (bool[] sent in new[] { Some(n), new bool[n], Enumerable.Repeat(true, n).ToArray() })
                {
                    Assert.Equal(sent, TimelineFlags.Read(TimelineFlags.Pack(Print, sent), Print, n));
                }
            }
        }

        [Fact]
        public void Flags_OfTheGamesInvasion_AreSmall()
        {
            Assert.Equal(37, TimelineFlags.Pack(Print, Some(202)).Length); // whole it is half a megabyte
        }

        [Fact]
        public void Flags_ForAnotherList_AreRefused()
        {
            byte[] wire = TimelineFlags.Pack(Print, Some(202));
            Assert.Null(TimelineFlags.Read(wire, Print + 1, 202));
            Assert.Null(TimelineFlags.Read(wire, Print ^ (1UL << 63), 202));
            foreach (int n in new[] { -1, 0, 201, 203, 208, 210 }) { Assert.Null(TimelineFlags.Read(wire, Print, n)); }
        }

        [Fact]
        public void Flags_Damaged_AreRefused()
        {
            byte[] wire = TimelineFlags.Pack(Print, Some(202));
            Assert.Null(TimelineFlags.Read(null, Print, 202));
            Assert.Null(TimelineFlags.Read(new byte[0], Print, 0));
            for (int n = 0; n < wire.Length; n++) { Assert.Null(TimelineFlags.Read(wire.Take(n).ToArray(), Print, 202)); }
            Assert.Null(TimelineFlags.Read(wire.Concat(new byte[1]).ToArray(), Print, 202));
            for (int i = 0; i < 11; i++)
            {
                byte[] odd = (byte[])wire.Clone();
                odd[i] ^= 0x10;
                Assert.Null(TimelineFlags.Read(odd, Print, 202));
            }
        }

        [Fact]
        public void Enough_OnlyForALongListTheGuestHas()
        {
            Assert.True(TimelineFlags.Enough(true, true, Print, Print, 202, false));
            Assert.True(TimelineFlags.Enough(true, true, Print, Print, TimelineFlags.MinSteps, false));
            Assert.False(TimelineFlags.Enough(false, true, Print, Print, 202, false)); // switched off
            Assert.False(TimelineFlags.Enough(true, false, 0, Print, 202, false)); // never sent, nor in a save
            Assert.False(TimelineFlags.Enough(true, false, Print, Print, 202, false));
            Assert.False(TimelineFlags.Enough(true, true, Print, Print + 1, 203, false)); // more than flags changed
            Assert.False(TimelineFlags.Enough(true, true, Print, Print, TimelineFlags.MinSteps - 1, false));
            Assert.False(TimelineFlags.Enough(true, true, Print, Print, TimelineFlags.MaxSteps + 1, false));
            Assert.False(TimelineFlags.Enough(true, true, Print, Print, 202, true)); // an old number on a new thing
        }

        private static DeltaQueue.PendingOp Op(bool flags, bool remove = false)
        {
            return new DeltaQueue.PendingOp { EntityId = 483, ComponentId = 7, FlagsOnly = flags, Remove = remove, Payload = new byte[flags ? 37 : 5000] };
        }

        [Fact]
        public void Queue_FlagsNeverReplaceAWholeValueThatStillWaits()
        {
            var q = new DeltaQueue();
            Assert.False(q.WaitsWhole(483, 7));
            q.Put(Op(flags: false));
            Assert.True(q.WaitsWhole(483, 7));
            Assert.False(q.WaitsWhole(483, 8));
            Assert.False(q.WaitsWhole(484, 7));
            q.PendingMap.Clear(); // sent
            Assert.False(q.WaitsWhole(483, 7));
            q.Put(Op(flags: false, remove: true));
            Assert.True(q.WaitsWhole(483, 7));
        }

        [Fact]
        public void Queue_NewerFlagsAndNewerWholeValuesReplaceFlags()
        {
            var q = new DeltaQueue();
            q.Put(Op(flags: true));
            Assert.False(q.WaitsWhole(483, 7));
            q.Put(Op(flags: true));
            Assert.Equal(1, q.PendingCount);
            q.Put(Op(flags: false));
            Assert.Equal(1, q.PendingCount);
            Assert.True(q.WaitsWhole(483, 7));
            q.RecordDelete(483);
            Assert.False(q.WaitsWhole(483, 7));
        }

        [Fact]
        public void Wire_CarriesFlagsAsKind5_AndNothingAbove()
        {
            Assert.Equal(5, (byte)DeltaOpKind.TimelineFlags);
            byte[] flags = TimelineFlags.Pack(Print, Some(202));
            var msg = new StateDeltaMsg
            {
                SessionId = Sid, Seq = 1,
                Ops = new[] { new DeltaOp { EntityId = 483, Kind = DeltaOpKind.TimelineFlags, ComponentType = "Xenonauts.Strategy.Components.TimelineComponent", Payload = flags } },
            };
            byte[] wire = MsgCodec.Encode(msg);
            Assert.True(MsgCodec.TryDecode(wire, Sid, out NetMessage back));
            DeltaOp op = ((StateDeltaMsg)back).Ops[0];
            Assert.Equal(DeltaOpKind.TimelineFlags, op.Kind);
            Assert.Equal(Some(202), TimelineFlags.Read(op.Payload, Print, 202));
            msg.Ops[0].Kind = (DeltaOpKind)6;
            Assert.Null(MsgCodec.Encode(msg));
        }
    }
}
