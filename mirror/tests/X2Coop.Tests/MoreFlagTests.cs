using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using X2Coop.Net;
using X2Coop.Replication;

namespace X2Coop.Tests
{
    public class MoreFlagTests
    {
        private static readonly Guid Sid = new Guid("10325476-98ba-dcfe-0123-456789abcdef");

        private static DeltaOp Op(int id, string type, int payload)
        { return new DeltaOp { EntityId = id, Kind = DeltaOpKind.SetComponent, ComponentType = type, Payload = payload < 0 ? null : new byte[payload] }; }

        private static List<DeltaOp> Many(int n, int payload)
        { return Enumerable.Range(0, n).Select(i => Op(i, "Some.Component", payload)).ToList(); }

        private static StateDeltaMsg Decode(byte[] wire)
        {
            NetMessage back;
            Assert.True(MsgCodec.TryDecode(wire, Sid, out back));
            return Assert.IsType<StateDeltaMsg>(back);
        }

        private static void RoundTrip(bool more)
        {
            byte[] wire = MsgCodec.Encode(new StateDeltaMsg
            { SessionId = Sid, Seq = 0x0102030405060708L, HostSendTicks = 638000000000099999L, More = more, Ops = new[] { Op(-5, "T", 3) } });
            Assert.Equal((byte)(more ? 1 : 0), wire[MsgCodec.EnvelopeSize]); // first body byte
            StateDeltaMsg m = Decode(wire);
            Assert.Equal(more, m.More);
            Assert.Equal(0x0102030405060708L, m.Seq);
            Assert.Equal(638000000000099999L, m.HostSendTicks);
            Assert.Equal(-5, m.Ops[0].EntityId);
            Assert.Equal(3, m.Ops[0].Payload.Length);
            Assert.Equal(wire, MsgCodec.Encode(m));
        }

        [Fact] public void More_True_RoundTrips() { RoundTrip(true); }
        [Fact] public void More_False_RoundTrips() { RoundTrip(false); }
        [Fact] public void More_DefaultsToFalse() { Assert.False(new StateDeltaMsg().More); }

        [Fact]
        public void PackerSize_MatchesEncodedLength()
        {
            var sets = new[]
            {
                new DeltaOp[0], new[] { Op(1, null, -1) }, new[] { Op(1, "T", 0) },
                new[] { Op(1, "Caf\u00e9.\u6f22", 7), Op(2, "B", 1000) }, Many(300, 11).ToArray(),
            };
            foreach (DeltaOp[] ops in sets)
            {
                foreach (bool more in new[] { false, true })
                {
                    byte[] wire = MsgCodec.Encode(new StateDeltaMsg { SessionId = Sid, Seq = 1, More = more, Ops = ops });
                    Assert.NotNull(wire);
                    Assert.Equal(wire.Length, DeltaPacker.MsgWireBytes(ops));
                }
            }
        }

        [Fact]
        public void PosDelta_PackerSize_IsOneByteOver_NeverUnder()
        {
            DeltaOp[] ops = Many(3, 20).ToArray();
            byte[] wire = MsgCodec.Encode(new PosDeltaMsg { SessionId = Sid, Seq = 1, Ops = ops });
            Assert.Equal(wire.Length + 1, DeltaPacker.MsgWireBytes(ops));
        }

        [Fact]
        public void FullChunk_AtExactCap_Encodes()
        {
            // Fill MaxMessageSize to the last byte: a header undercount would make the codec reject it.
            var ops = new List<DeltaOp>();
            int left = Protocol.MaxMessageSize - DeltaPacker.FixedBytes, perOp = DeltaPacker.OpWireBytes(Op(0, "T", 1000));
            while (left >= 2 * perOp) { ops.Add(Op(ops.Count, "T", 1000)); left -= perOp; }
            ops.Add(Op(ops.Count, "T", left - DeltaPacker.OpWireBytes(Op(0, "T", 0))));
            List<DeltaOp[]> chunks = DeltaPacker.Split(ops, Protocol.MaxMessageSize);
            Assert.Single(chunks);
            byte[] wire = MsgCodec.Encode(new StateDeltaMsg { SessionId = Sid, Seq = 1, Ops = chunks[0] });
            Assert.NotNull(wire);
            Assert.Equal(Protocol.MaxMessageSize, wire.Length);
        }

        // --- the real DeltaSender.EmitReliable body ---

        private static void CheckTick(List<byte[]> wires, long firstSeq, int ops)
        {
            int total = 0;
            for (int i = 0; i < wires.Count; i++)
            {
                StateDeltaMsg m = Decode(wires[i]);
                Assert.Equal(firstSeq + i, m.Seq);
                Assert.Equal(i < wires.Count - 1, m.More);
                total += m.Ops.Length;
            }
            Assert.Equal(ops, total);
        }

        [Fact]
        public void Sender_LastChunkOfEachTick_HasMoreFalse()
        {
            var r = new Runner { SessionId = Sid };
            MirrorState.LastDeltaSeq = 40;
            SenderSlice.Emit(r, Many(200, 2000), false);
            int first = r.Transport.Sent.Count;
            Assert.True(first > 2, "chunks=" + first);
            CheckTick(r.Transport.Sent, 41, 200);
            SenderSlice.Emit(r, Many(1, 5), false); // next tick: a single message is its own last chunk
            Assert.Equal(first + 1, r.Transport.Sent.Count);
            CheckTick(r.Transport.Sent.Skip(first).ToList(), 41 + first, 1);
        }

        [Fact]
        public void Sender_JoinBuffer_KeepsFlagsAndOrder()
        {
            var r = new Runner { SessionId = Sid };
            MirrorState.LastDeltaSeq = 0;
            SenderSlice._q = new DeltaQueue();
            SenderSlice.Emit(r, Many(200, 2000), true);
            Assert.Empty(r.Transport.Sent);
            List<byte[]> buffered = SenderSlice._q.DrainJoin();
            Assert.True(buffered.Count > 2);
            CheckTick(buffered, 1, 200);
        }
    }
}
