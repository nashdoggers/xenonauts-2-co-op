using System;
using X2Coop.Net;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>Aircraft orders from the game's own buttons: the entity in the list, and the patrol order.</summary>
    public class AircraftOrderTests
    {
        private static readonly Guid Sid = Guid.NewGuid();

        private static AircraftViewMsg View(int id)
        {
            return new AircraftViewMsg
            {
                SessionId = Sid, Epoch = Sid, Open = true,
                Items = new[] { new AircraftItem { Key = 7, Kind = AircraftKind.Squadron, CanOrder = true, Name = "Angel", Status = "on patrol", Id = id } },
            };
        }

        private static AircraftOrderMsg Order(AircraftAction action)
        {
            return new AircraftOrderMsg { SessionId = Sid, Epoch = Sid, Sequence = 1L, Action = action, Units = new[] { 7 } };
        }

        [Fact]
        public void TheListNamesTheHostsEntity()
        {
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(View(4711)), Sid, out NetMessage back));
            Assert.Equal(4711, ((AircraftViewMsg)back).Items[0].Id);
        }

        [Fact]
        public void AnEntityThatCannotBeIsNeitherSentNorRead()
        {
            Assert.Null(MsgCodec.Encode(View(-1)));
            byte[] wire = MsgCodec.Encode(View(0x01020304));
            int at = wire.Length - 4; // the last field of the last line
            Assert.Equal(new byte[] { 4, 3, 2, 1 }, new[] { wire[at], wire[at + 1], wire[at + 2], wire[at + 3] });
            wire[at + 3] = 0xFF;
            Assert.False(MsgCodec.TryDecode(wire, Sid, out NetMessage _));
        }

        [Fact]
        public void PatrolIsAnOrderAndTheNextNumberIsNot()
        {
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(Order(AircraftAction.Patrol)), Sid, out NetMessage back));
            Assert.Equal(AircraftAction.Patrol, ((AircraftOrderMsg)back).Action);
            Assert.Null(MsgCodec.Encode(Order(AircraftAction.Patrol + 1)));
            Assert.Null(MsgCodec.Encode(Order(0)));
        }
    }
}
