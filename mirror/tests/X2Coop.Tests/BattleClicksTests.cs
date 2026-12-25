using System;
using System.Linq;
using X2Coop.Battle;
using X2Coop.Net;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>The parts of commanding soldiers by clicking that need no game.</summary>
    public class BattleClicksTests
    {
        private static readonly Guid Session = new Guid("99999999-2222-3333-4444-555555555555");

        private static BattleSoldier Man(string name, bool yours, bool able)
        {
            return new BattleSoldier { Name = name, Yours = yours, Able = able };
        }

        private static BattleSquadMsg Turn(params BattleSoldier[] soldiers)
        {
            return new BattleSquadMsg { SessionId = Session, Epoch = Session, Round = 2, PlayersTurn = true, Soldiers = soldiers };
        }

        [Fact]
        public void Octant_FollowsTheNeighbourList()
        {
            // The same eight steps as BattleOrders.Around, in its order.
            int[,] around = { { 1, 0 }, { 1, 1 }, { 0, 1 }, { -1, 1 }, { -1, 0 }, { -1, -1 }, { 0, -1 }, { 1, -1 } };
            for (int n = 0; n < 8; n++)
            {
                Assert.Equal(n, BattleRules.Octant(around[n, 0], around[n, 1]));
                Assert.Equal(n, BattleRules.Octant(around[n, 0] * 14, around[n, 1] * 14));
            }
            Assert.Equal(0, BattleRules.Octant(10, 2));
            Assert.Equal(0, BattleRules.Octant(10, -2));
            Assert.Equal(6, BattleRules.Octant(1, -9));
            Assert.Equal(-1, BattleRules.Octant(0, 0));
        }

        [Fact]
        public void Choices_StartOffAndCommandingNeedsWatching()
        {
            var c = new HostChoices(() => false, () => false);
            Assert.False(c.Watch);
            Assert.False(c.Command);
            c.SetCommand(true);
            Assert.True(c.Watch);
            Assert.True(c.Command);
            c.SetCommand(false);
            Assert.True(c.Watch); // still watching
            c.SetCommand(true);
            c.SetWatch(false);
            Assert.False(c.Watch);
            Assert.False(c.Command);
        }

        [Fact]
        public void Choices_StartOptionsHoldUntilTheHostChooses()
        {
            var c = new HostChoices(() => true, () => true);
            Assert.True(c.Watch);
            Assert.True(c.Command);
            c.SetWatch(false);
            Assert.False(c.Watch);
            Assert.False(c.Command);
            c.SetWatch(true);
            Assert.False(c.Command); // giving sight back does not give command back
        }

        [Fact]
        public void Share_StepsFromHalfAndStaysInBounds()
        {
            var c = new HostChoices(() => false, () => false);
            Assert.Equal(0, c.Share);
            c.StepShare(-1);
            Assert.Equal(3, c.Share);
            c.StepShare(-1); c.StepShare(-1); c.StepShare(-1);
            Assert.Equal(1, c.Share);
            for (int i = 0; i < 40; i++) { c.StepShare(1); }
            Assert.Equal(HostChoices.MaxShare, c.Share);
            c.SetShare(0);
            Assert.Equal("half of the soldiers", BattleWords.Share(c.Share));
            Assert.Equal("1 soldier", BattleWords.Share(1));
            Assert.Equal("3 soldiers", BattleWords.Share(3));
            Assert.Equal(0, new HostChoices(() => false, () => false, -5).Share);
        }

        [Fact]
        public void Status_SaysWhoseTurnItIs()
        {
            BattleSquadMsg s = Turn(Man("Ann", true, true), Man("Bob", false, true));
            Assert.Equal("Your turn. You command Ann.", BattleWords.Status(s, false, 0));
            s.HostReady = true;
            Assert.Contains("Your turn. The host is waiting for you.", BattleWords.Status(s, false, 0));
            s.PlayersTurn = false;
            Assert.Equal("Wait for your turn.", BattleWords.Status(s, false, 0));
        }

        [Fact]
        public void Status_SaysWhenAnOrderIsOnItsWay()
        {
            BattleSquadMsg s = Turn(Man("Ann", true, true));
            Assert.Equal("Asking the host...", BattleWords.Status(s, true, 0));
            Assert.Contains("2 more", BattleWords.Status(s, true, 2));
            s.GuestReady = true;
            Assert.Contains("You ended your turn.", BattleWords.Status(s, false, 0));
        }

        [Fact]
        public void Status_CoversASquadThatCannotAct()
        {
            Assert.Equal("You command no soldier right now. The host can give you one.", BattleWords.Status(Turn(Man("Bob", false, true)), false, 0));
            Assert.Equal("None of your soldiers can act. The host ends the turn.", BattleWords.Status(Turn(Man("Ann", true, false)), false, 0));
        }

        [Fact]
        public void Status_KeepsLongSquadsShort()
        {
            string three = BattleWords.Status(Turn(Man("Ann", true, true), Man("Cy", true, true), Man("Di", true, true)), false, 0);
            Assert.Contains("Ann, Cy and Di.", three);
            string six = BattleWords.Status(Turn(Enumerable.Range(1, 6).Select(n => Man("S" + n, true, true)).ToArray()), false, 0);
            Assert.Contains("S1, S2 and 4 more.", six);
        }

        [Fact]
        public void Wire_KeepsTheHostsNumbers()
        {
            BattleSquadMsg s = Turn(new BattleSoldier
            {
                Key = 3, Id = 1201, Name = "Ann", Yours = true,
                Items = new[] { new BattleItem { Key = 4, Id = 1300, Name = "Rifle", Ammo = 5, AmmoMax = 20, Modes = new[] { "single" }, Costs = new[] { 9 } } },
            });
            s.Targets = new[] { new BattleTarget { Key = 8, Id = 1555, Name = "Unit", Floor = 1, I = 3, J = 5 } };
            var back = (BattleSquadMsg)Travel(s);
            Assert.Equal(1201, back.Soldiers[0].Id);
            Assert.Equal(1300, back.Soldiers[0].Items[0].Id);
            Assert.Equal(9, back.Soldiers[0].Items[0].Costs[0]);
            Assert.Equal(1555, back.Targets[0].Id);
            Assert.Equal(5, back.Targets[0].J);

            var o = new BattleOrder { Epoch = Session, Sequence = 4, Round = 2, Action = BattleAction.Use, Soldier = 3, Thing = 777 };
            Assert.Equal(777, ((BattleOrderMsg)Travel(new BattleOrderMsg { SessionId = Session, Order = o })).Order.Thing);
        }

        [Fact]
        public void Wire_AClosedListIsEmptyAndHasNoBattle()
        {
            var back = (BattleSquadMsg)Travel(new BattleSquadMsg { SessionId = Session });
            Assert.Equal(Guid.Empty, back.Epoch);
            Assert.Equal(0, back.Soldiers.Length);
            Assert.False(back.PlayersTurn);
        }

        private static NetMessage Travel(NetMessage m)
        {
            NetMessage back;
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(m), Session, out back));
            return back;
        }
    }
}
