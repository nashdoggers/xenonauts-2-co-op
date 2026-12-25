using System;
using Xunit;
using X2Coop.Net;
using X2Coop.Orders;

namespace X2Coop.Tests
{
    /// <summary>What the game's own building and hiring screens need on the wire.</summary>
    public class BuildOrderTests
    {
        private static readonly Guid Session = new Guid("00000000-0000-0000-0000-0000000000b1");

        private static BuildOrderMsg Hire(params int[] also)
        {
            return new BuildOrderMsg
            {
                SessionId = Session, Epoch = Session, Sequence = 1, Action = BuildAction.HireSoldier, BaseKey = 1, Target = 2, Quantity = 1, Also = also,
            };
        }

        private static T Trip<T>(T msg) where T : NetMessage
        {
            NetMessage back;
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(msg), Session, out back));
            return Assert.IsType<T>(back);
        }

        [Fact]
        public void EverySoldierOfAnOrder_Arrives()
        {
            Assert.Equal(new[] { 7, 8, 9 }, Trip(Hire(7, 8, 9)).Also);
            Assert.Empty(Trip(Hire()).Also);
            Assert.Equal(BuildOrderMsg.MaxAlso, Trip(Hire(new int[BuildOrderMsg.MaxAlso])).Also.Length);
        }

        [Fact]
        public void AnotherSoldier_IsAnotherOrder()
        {
            Assert.True(Hire(7, 8).SameAs(Trip(Hire(7, 8))));
            Assert.False(Hire(7, 8).SameAs(Hire(7, 9)));
            Assert.False(Hire(7, 8).SameAs(Hire(7)));
        }

        [Fact]
        public void TooManySoldiers_AreNeitherSentNorRead()
        {
            byte[] tooMany = null;
            try { tooMany = MsgCodec.Encode(Hire(new int[BuildOrderMsg.MaxAlso + 1])); } catch (Exception) { }
            Assert.Null(tooMany);

            byte[] wire = MsgCodec.Encode(Hire());
            Assert.Equal(0, wire[wire.Length - 1]); // the number of further soldiers ends the message
            Array.Resize(ref wire, wire.Length + 4 * (BuildOrderMsg.MaxAlso + 1));
            wire[wire.Length - 1 - 4 * (BuildOrderMsg.MaxAlso + 1)] = BuildOrderMsg.MaxAlso + 1;
            NetMessage back;
            Assert.False(MsgCodec.TryDecode(wire, Session, out back));
        }

        [Fact]
        public void TheView_NamesBaseBuildingAndSoldierSurely()
        {
            BuildViewMsg v = Trip(new BuildViewMsg
            {
                SessionId = Session, Epoch = Session, Allowed = true,
                Bases = new[] { new BuildBase { Key = 1, Name = "A", Width = 1, Depth = 1, Cells = new byte[1], Entity = 812 }, new BuildBase { Key = 2, Name = "A", Width = 1, Depth = 1, Cells = new byte[1], Entity = 4000 } },
                Types = new[] { new BuildType { Key = 3, Name = "Lab", Width = 2, Depth = 1, Path = "construction/building/lab" }, new BuildType { Key = 4, Name = "Lab", Width = 2, Depth = 1 } },
                Hires = new[] { new BuildHire { Action = BuildAction.HireSoldier, Key = 5, Name = "B", Entity = 77 }, new BuildHire { Action = BuildAction.HireStaff, Key = 1, Name = "Scientist", Entity = -1 } },
            });
            Assert.Equal(new[] { 812, 4000 }, new[] { v.Bases[0].Entity, v.Bases[1].Entity });
            Assert.Equal(new[] { "construction/building/lab", "" }, new[] { v.Types[0].Path, v.Types[1].Path });
            Assert.Equal(new[] { 77, -1 }, new[] { v.Hires[0].Entity, v.Hires[1].Entity });
        }
    }
}
