// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using X2Coop.Net;
using X2Coop.Orders;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>A click on the game's project screens becomes the right order, or a word why not.</summary>
    public class ProjectRulesTests
    {
        private const int Queue = 100;
        private static readonly Guid Session = new Guid("00000000-0000-0000-0000-0000000000b1");

        /// <summary>Two bases. The first one's queue holds entities 51, 52, 53 with keys 1, 2, 3; 60 and 61 may be ordered. The names say nothing.</summary>
        private static EngineeringViewMsg View()
        {
            return new EngineeringViewMsg
            {
                SessionId = Session, Allowed = true,
                Items = new[] { new EngineeringItem { Key = 7, Name = "Same", Cost = "", Id = 60 }, new EngineeringItem { Key = 8, Name = "Same", Cost = "", Id = 61 } },
                Bases = new[]
                {
                    new EngineeringBase
                    {
                        Key = 20, Name = "Base", QueueId = Queue, Can = new byte[2],
                        Queue = new[]
                        {
                            new EngineeringTask { Key = 1, Name = "Same", Total = 1, Id = 51 }, new EngineeringTask { Key = 2, Name = "Same", Total = 1, Id = 52 },
                            new EngineeringTask { Key = 3, Name = "Same", Total = 1, Id = 53 },
                        },
                    },
                    new EngineeringBase { Key = 21, Name = "Base", QueueId = Queue + 1, Can = new byte[2] },
                },
            };
        }

        private static string Ask(ProjectClick click, int queue, int id, out EngineeringAction action, out int at, out int target)
        {
            EngineeringBase b;
            string no = ProjectRules.Resolve(View(), click, queue, id, out b, out action, out target);
            at = b == null ? 0 : b.Key;
            return no;
        }

        [Fact]
        public void AClick_BecomesTheOrderForWhatWasClicked()
        {
            Becomes(ProjectClick.Add, Queue, 61, EngineeringAction.Add, 20, 8);
            Becomes(ProjectClick.AddUnstaffed, Queue + 1, 60, EngineeringAction.AddUnstaffed, 21, 7);
            Becomes(ProjectClick.More, Queue, 52, EngineeringAction.More, 20, 2);
            Becomes(ProjectClick.Up, Queue, 52, EngineeringAction.MoveUp, 20, 2);
            Becomes(ProjectClick.Down, Queue, 52, EngineeringAction.MoveUp, 20, 3); // the next one goes up
        }

        private static void Becomes(ProjectClick click, int queue, int id, EngineeringAction action, int at, int target)
        {
            EngineeringAction a;
            int b, t;
            Assert.Null(Ask(click, queue, id, out a, out b, out t));
            Assert.Equal(action, a);
            Assert.Equal(at, b);
            Assert.Equal(target, t);
        }

        [Fact]
        public void AClickThatCannotBeAnOrder_SaysWhy()
        {
            Refused(ProjectClick.Up, Queue, 51);        // first
            Refused(ProjectClick.Down, Queue, 53);      // last
            Refused(ProjectClick.Add, Queue, 51);       // not on offer
            Refused(ProjectClick.More, Queue, 60);      // not in the queue
            Refused(ProjectClick.More, Queue + 1, 52);  // in another base's queue
            Refused(ProjectClick.Add, Queue + 2, 60);   // no such queue
            Refused(ProjectClick.Add, -1, 60);          // the guest's copy does not know the host's number
            Refused(ProjectClick.More, Queue, -1);
        }

        private static void Refused(ProjectClick click, int queue, int id)
        {
            EngineeringAction a;
            int b, t;
            Assert.False(string.IsNullOrEmpty(Ask(click, queue, id, out a, out b, out t)));
        }

        [Fact]
        public void Research_IsFoundByTheHostsNumber()
        {
            var v = new ResearchViewMsg { Keys = new[] { 3, 8 }, Names = new[] { "Same", "Same" }, Ids = new[] { 40, 41 } };
            Assert.Equal(8, ProjectRules.ResearchKey(v, 41));
            Assert.Equal(0, ProjectRules.ResearchKey(v, 8));
            Assert.Equal(0, ProjectRules.ResearchKey(v, -1));
        }

        [Fact]
        public void QuickClicksOnPlus_AddUp_AndAnotherButtonHasToWait()
        {
            var w = new ProjectWish();
            for (int i = 0; i < 5; i++) { Assert.True(w.Keep(ProjectClick.More, Queue, 51, 1)); }
            Assert.Equal(5, w.Units);
            Assert.False(w.Keep(ProjectClick.More, Queue, 52, 1));
            Assert.False(w.Keep(ProjectClick.Up, Queue, 51, 1));
            Assert.False(w.Keep(ProjectClick.More, Queue, 51, EngineeringLimits.More)); // more than the host takes
            Assert.Equal(5, w.Units);
            w.Clear();
            Assert.True(w.Keep(ProjectClick.Up, Queue, 51, 1));
            Assert.False(w.Keep(ProjectClick.Up, Queue, 51, 1)); // one order moves one place
            w.Clear();
            Assert.True(w.Keep(ProjectClick.Add, Queue, 60, EngineeringLimits.Units));
            Assert.False(w.Keep(ProjectClick.Add, Queue, 60, 1));
        }

        [Fact]
        public void TheHostsNumbers_ArriveWithTheLists()
        {
            NetMessage back;
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(View()), Session, out back));
            var v = (EngineeringViewMsg)back;
            Assert.Equal(61, v.Items[1].Id);
            Assert.Equal(Queue, v.Bases[0].QueueId);
            Assert.Equal(Queue + 1, v.Bases[1].QueueId);
            Assert.Equal(53, v.Bases[0].Queue[2].Id);
            var r = new ResearchViewMsg { SessionId = Session, Keys = new[] { 3, 8 }, Names = new[] { "A", "B" }, Ids = new[] { 40, 41 } };
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(r), Session, out back));
            Assert.Equal(new[] { 40, 41 }, ((ResearchViewMsg)back).Ids);
        }

        [Fact]
        public void ResearchList_WithoutANumberForEach_IsNotEncoded()
        {
            Log.Clear();
            Assert.Null(MsgCodec.Encode(new ResearchViewMsg { SessionId = Session, Keys = new[] { 3 }, Names = new[] { "A" } }));
        }
    }
}
