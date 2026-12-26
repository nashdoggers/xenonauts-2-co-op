using System;
using System.Linq;
using X2Coop.Battle;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>The checks on guest soldier orders that need no game.</summary>
    public class BattleRulesTests
    {
        private static readonly Guid Battle = new Guid("11111111-2222-3333-4444-555555555555");

        private static BattleOrder Order(BattleAction a)
        {
            return new BattleOrder { Epoch = Battle, Sequence = 1, Round = 1, Action = a, Soldier = 3 };
        }

        [Fact]
        public void WellFormed_WantsWhatEachActionNeeds()
        {
            Assert.True(BattleRules.WellFormed(Order(BattleAction.Crouch)));
            Assert.True(BattleRules.WellFormed(Order(BattleAction.Move)));
            Assert.False(BattleRules.WellFormed(Order(BattleAction.None)));
            Assert.False(BattleRules.WellFormed(Order((BattleAction)200)));
            Assert.True(BattleRules.WellFormed(Order(BattleAction.Extract)));
            Assert.False(BattleRules.WellFormed(Order(BattleAction.Stop))); // never an order of its own
            Assert.False(BattleRules.WellFormed(Order(BattleAction.Attack))); // no fire mode
            BattleOrder o = Order(BattleAction.Attack);
            o.Mode = "single";
            Assert.True(BattleRules.WellFormed(o));
            o.Mode = new string('x', BattleRules.MaxModeChars + 1);
            Assert.False(BattleRules.WellFormed(o));
        }

        [Fact]
        public void WellFormed_NewOrdersNeedTheirItem()
        {
            Assert.True(BattleRules.WellFormed(Order(BattleAction.Release)));
            Assert.True(BattleRules.WellFormed(Order(BattleAction.Focus)));
            foreach (BattleAction a in new[] { BattleAction.Equip, BattleAction.WatchOn, BattleAction.WatchOff })
            {
                BattleOrder o = Order(a);
                Assert.False(BattleRules.WellFormed(o));
                o.Item = 9;
                Assert.True(BattleRules.WellFormed(o));
            }
            BattleOrder keep = Order(BattleAction.Reserve);
            Assert.False(BattleRules.WellFormed(keep));
            keep.Mode = "single";
            Assert.False(BattleRules.WellFormed(keep)); // of which weapon?
            keep.Item = 9;
            Assert.True(BattleRules.WellFormed(keep));
            keep.Item = 0;
            keep.Mode = BattleRules.CrouchMode;
            Assert.True(BattleRules.WellFormed(keep));
        }

        [Fact]
        public void WellFormed_RefusesANegativeThing()
        {
            BattleOrder o = Order(BattleAction.Use);
            o.Thing = 5000;
            Assert.True(BattleRules.WellFormed(o));
            o.Thing = -1;
            Assert.False(BattleRules.WellFormed(o));
        }

        private static BattleOrder For(int soldier, BattleAction a) { return new BattleOrder { Soldier = soldier, Action = a }; }

        [Fact]
        public void Queue_KeepsTheOrderOfClicks()
        {
            var q = new OrderQueue();
            BattleOrder o;
            Assert.False(q.Next(out o));
            Assert.True(q.Add(For(1, BattleAction.Move), For(1, BattleAction.Attack)));
            Assert.True(q.Next(out o));
            Assert.Equal(BattleAction.Move, o.Action);
            q.Answered(1, BattleCode.Done);
            Assert.True(q.Next(out o));
            Assert.Equal(BattleAction.Attack, o.Action);
            Assert.Equal(0, q.Count);
        }

        [Fact]
        public void Queue_AFailedStepDropsOnlyThatSoldiersNextSteps()
        {
            foreach (BattleCode bad in new[] { BattleCode.Stopped, BattleCode.NoPath, BattleCode.NotYours, BattleCode.Unknown })
            {
                var q = new OrderQueue();
                q.Add(For(1, BattleAction.Attack));
                q.Add(For(2, BattleAction.Crouch));
                q.Answered(1, bad);
                BattleOrder o;
                Assert.Equal(1, q.Count);
                Assert.True(q.Next(out o));
                Assert.Equal(2, o.Soldier);
            }
        }

        [Fact]
        public void Queue_AlreadyHoldingTheWeaponIsNoReasonNotToShoot()
        {
            var q = new OrderQueue();
            q.Add(For(1, BattleAction.Attack));
            q.Answered(1, BattleCode.AlreadySo);
            Assert.Equal(1, q.Count);
        }

        [Fact]
        public void Queue_TakesAllStepsOrNone()
        {
            var q = new OrderQueue();
            for (int i = 0; i < OrderQueue.Max - 1; i++) { Assert.True(q.Add(For(1, BattleAction.Move))); }
            Assert.False(q.Add(For(1, BattleAction.Move), For(1, BattleAction.Attack)));
            Assert.Equal(OrderQueue.Max - 1, q.Count);
            Assert.True(q.Add(For(1, BattleAction.Turn)));
            Assert.False(q.Add(For(1, BattleAction.Turn)));
            q.Clear();
            Assert.Equal(0, q.Count);
        }

        [Fact]
        public void WellFormed_RefusesNumbersOutOfRange()
        {
            BattleOrder o = Order(BattleAction.Move);
            o.I = -1;
            Assert.False(BattleRules.WellFormed(o));
            o.I = BattleRules.MaxCoordinate;
            Assert.False(BattleRules.WellFormed(o));
            o = Order(BattleAction.Stand);
            o.Soldier = 0;
            Assert.False(BattleRules.WellFormed(o));
            o = Order(BattleAction.Stand);
            o.Target = -7;
            Assert.False(BattleRules.WellFormed(o));
            o = Order(BattleAction.Stand);
            o.Sequence = 0;
            Assert.False(BattleRules.WellFormed(o));
        }

        [Fact]
        public void Gate_TakesEachNumberOnce()
        {
            var g = new OrderGate(Battle);
            Assert.Equal(BattleCode.None, g.Admit(Battle, 1, 0));
            Assert.Equal(BattleCode.Repeated, g.Admit(Battle, 1, 1));
            Assert.Equal(BattleCode.None, g.Admit(Battle, 5, 2));
            Assert.Equal(BattleCode.Repeated, g.Admit(Battle, 4, 3));
            Assert.Equal(5L, g.LastSequence);
        }

        [Fact]
        public void Gate_AnotherBattleDoesNotUseUpANumber()
        {
            var g = new OrderGate(Battle);
            Assert.Equal(BattleCode.OldBattle, g.Admit(Guid.Empty, 9, 0));
            Assert.Equal(0L, g.LastSequence);
            Assert.Equal(BattleCode.None, g.Admit(Battle, 1, 0));
        }

        [Fact]
        public void Gate_SlowsAFloodAndRecovers()
        {
            var g = new OrderGate(Battle);
            int taken = 0;
            for (int i = 1; i <= 100; i++) { if (g.Admit(Battle, i, 10) == BattleCode.None) { taken++; } }
            Assert.Equal((int)OrderGate.Burst, taken);
            Assert.Equal(BattleCode.TooFast, g.Admit(Battle, 200, 10.1));
            Assert.Equal(BattleCode.None, g.Admit(Battle, 200, 11));
        }

        [Fact]
        public void Gate_JunkCountsTowardsTheLimit()
        {
            var g = new OrderGate(Battle);
            for (int i = 0; i < (int)OrderGate.Burst; i++) { g.Admit(Guid.Empty, 1, 5); }
            Assert.Equal(BattleCode.TooFast, g.Admit(Guid.Empty, 1, 5));
        }

        [Fact]
        public void Split_GivesTheGuestTheSecondHalf()
        {
            // The host's click on the guest's soldier, and all that must still go through.
            Assert.True(BattleRules.HostMayNot(true, true, false, false, true));
            Assert.False(BattleRules.HostMayNot(true, false, false, false, true));  // the host's own soldier
            Assert.False(BattleRules.HostMayNot(false, true, false, false, true));  // the game itself, such as ducking
            Assert.False(BattleRules.HostMayNot(true, true, true, false, true));    // the guest's order
            Assert.False(BattleRules.HostMayNot(true, true, false, true, true));    // a step of the guest's running order
            Assert.False(BattleRules.HostMayNot(true, true, false, false, false));  // reaction fire in the aliens' turn
            Assert.Contains("Sgt. Test", BattleWords.NotYours("Sgt. Test"));
            Assert.Contains("that soldier", BattleWords.NotYours(null));
            Assert.False(BattleRules.GuestOwnsByDefault(0, 1, 0));
            Assert.False(BattleRules.GuestOwnsByDefault(3, 7, 0));
            Assert.True(BattleRules.GuestOwnsByDefault(4, 7, 0));
            Assert.False(BattleRules.GuestOwnsByDefault(3, 8, 0));
            Assert.True(BattleRules.GuestOwnsByDefault(4, 8, 0));
        }

        [Fact]
        public void Carry_WantsAnItemAndAPlaceItKnows()
        {
            BattleOrder o = Order(BattleAction.Carry);
            o.Thing = 0;
            o.Mode = BattlePlaces.Belt;
            Assert.False(BattleRules.WellFormed(o));
            o.Thing = 12;
            foreach (string place in BattlePlaces.All) { o.Mode = place; Assert.True(BattleRules.WellFormed(o)); }
            o.Mode = BattlePlaces.Unload;
            Assert.True(BattleRules.WellFormed(o));
            foreach (string place in new[] { null, "", "armour", "Belt" }) { o.Mode = place; Assert.False(BattleRules.WellFormed(o)); }
        }

        [Fact]
        public void Pack_OffersEveryOtherPlaceAndUnloadingInTheHandsOnly()
        {
            Assert.Equal("other belt pack ground unload", string.Join(" ", BattlePlaces.From(BattlePlaces.Hand, true).ToArray()));
            Assert.Equal("hand other belt pack", string.Join(" ", BattlePlaces.From(BattlePlaces.Ground, true).ToArray()));
            Assert.Equal("hand other belt ground", string.Join(" ", BattlePlaces.From(BattlePlaces.Pack, false).ToArray()));
            Assert.Equal("Backpack 5", BattleWords.Carry(BattlePlaces.Pack, 4.2f));
            Assert.Equal("Drop", BattleWords.Carry(BattlePlaces.Ground, -1f));
        }

        [Fact]
        public void Stop_FitsOnlyTheWalkItNames()
        {
            BattleOrder walk = Order(BattleAction.Move), stop = walk;
            stop.Action = BattleAction.Stop;
            Assert.True(BattleRules.Stops(stop, walk));
            Assert.False(BattleRules.Stops(walk, walk));
            BattleOrder other = stop;
            other.Sequence++;
            Assert.False(BattleRules.Stops(other, walk)); // too late: another order is running
            other = stop;
            other.Soldier++;
            Assert.False(BattleRules.Stops(other, walk));
            other = stop;
            other.Epoch = Guid.NewGuid();
            Assert.False(BattleRules.Stops(other, walk));
            BattleOrder shot = walk;
            shot.Action = BattleAction.Attack;
            Assert.False(BattleRules.Stops(stop, shot));
        }

        [Fact]
        public void Split_GivesTheGuestAsManyAsTheHostChose()
        {
            Func<int, int, int> guests = (count, share) => Enumerable.Range(0, count).Count(i => BattleRules.GuestOwnsByDefault(i, count, share));
            Assert.Equal(2, guests(10, 2));
            Assert.True(BattleRules.GuestOwnsByDefault(9, 10, 2)); // the last ones
            Assert.False(BattleRules.GuestOwnsByDefault(7, 10, 2));
            Assert.Equal(9, guests(10, 16)); // the host keeps one
            Assert.Equal(0, guests(1, 3));
            Assert.Equal(0, guests(0, 3));
        }

        [Fact]
        public void Vote_NeedsBothAndStartsAgainEachRound()
        {
            var v = new TurnVote();
            v.Begin(1);
            v.SetHost(true);
            Assert.False(v.MayEnd(true));
            Assert.True(v.MayEnd(false)); // the guest has nobody left who can act
            Assert.False(v.SetGuest(2, true));
            Assert.True(v.SetGuest(1, true));
            Assert.True(v.MayEnd(true));
            v.Begin(1);
            Assert.True(v.MayEnd(true));
            v.Begin(2);
            Assert.False(v.Host);
            Assert.False(v.Guest);
        }

        [Fact]
        public void Vote_AnOrderTakesTheGuestsEndOfTurnBack()
        {
            var v = new TurnVote();
            v.Begin(1);
            v.SetHost(true);
            v.SetGuest(1, true);
            Assert.False(v.Ordered(BattleCode.NoPath)); // refused: nothing happened
            Assert.False(v.Ordered(BattleCode.AlreadySo));
            Assert.True(v.MayEnd(true));
            Assert.True(v.Ordered(BattleCode.Done));    // over at once, such as overwatch
            Assert.False(v.MayEnd(true));
            v.SetGuest(1, true);
            Assert.True(v.Ordered(BattleCode.None));    // running, such as a walk
            Assert.False(v.MayEnd(true));
            Assert.True(v.Host);
        }

        [Fact]
        public void Vote_AnOrderTakesTheHostsEndOfTurnBack()
        {
            var v = new TurnVote();
            v.Begin(3);
            Assert.False(v.HostOrdered()); // nothing to take back, so nothing to tell the player
            v.SetHost(true);
            Assert.True(v.HostOrdered());
            Assert.False(v.Host);
            v.SetGuest(3, true);           // the friend's click no longer ends the turn under the host's hands
            Assert.False(v.MayEnd(true));
            Assert.False(v.MayEnd(false)); // nor does the friend's last soldier who falls
            Assert.False(v.HostOrdered());
            Assert.True(v.Guest);
            v.SetHost(true);
            Assert.True(v.MayEnd(true));
        }

        [Fact]
        public void Words_ForAHostWhoCannotSaveOrLeaveNow()
        {
            Assert.Equal("Not saved: a soldier is still moving. Try again in a moment.", BattleWords.NotSaved(true));
            Assert.Equal("Not saved: the game cannot save right now. Try again in a moment.", BattleWords.NotSaved(false));
            Assert.Equal("A soldier left the zone. The mission goes on.", BattleWords.LeftZone);
        }

        [Fact]
        public void Words_ForAHostWhoseFriendDoesNotSeeTheBattle()
        {
            Assert.Equal("Your friend cannot see this battle. Their soldiers are yours for now. End the turn when you are done.", BattleWords.Alone(false, true));
            Assert.Equal("Your friend left this battle. Their soldiers are yours for now. End the turn when you are done.", BattleWords.Alone(true, true));
            Assert.Equal("Your friend left this battle.", BattleWords.Alone(true, false)); // they only watched
            Assert.Contains("just give an order", BattleWords.HostWaits);
            Assert.Contains("Press End turn again", BattleWords.HostPlaysOn);
        }
    }
}
