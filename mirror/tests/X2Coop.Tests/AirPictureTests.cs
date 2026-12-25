using X2Coop.AirWatch;
using X2Coop.Net;
using Xunit;

namespace X2Coop.Tests
{
    public class AirPictureTests
    {
        private static AirCombatFrameMsg Frame(int number, float x, byte heading, ushort hp = 100)
        {
            return new AirCombatFrameMsg
            {
                Number = number,
                Units = new[] { new AirUnitFrame { Id = 1, X = AirCombatFrameMsg.Pack(x), Z = AirCombatFrameMsg.Pack(-4f), Heading = heading, HitPoints = hp } },
            };
        }

        private static AirPicture Picture()
        {
            var p = new AirPicture();
            p.SetRoster(new[] { new AirUnitInfo { Id = 1, Name = "Angel", HitPoints = 100 } });
            return p;
        }

        [Fact]
        public void Aircraft_GlidesBetweenFrames_AndStopsAtTheLastOne()
        {
            AirPicture p = Picture();
            Assert.True(p.Add(Frame(1, 10f, 0), 1f));
            Assert.Equal(10f, p.Find(1).X);
            Assert.True(p.Add(Frame(2, 20f, 0), 1.1f));
            p.Step(1.15f);
            Assert.True(p.Find(1).X > 14f && p.Find(1).X < 16f);
            p.Step(9f);
            Assert.Equal(20f, p.Find(1).X);
            Assert.Equal(-4f, p.Find(1).Z);
        }

        [Fact]
        public void Square_FitsOnTheScreen()
        {
            Fits(1920f, 1080f, 520f);
            Fits(2560f, 1080f, 520f);   // very wide
            Fits(1280f, 720f, 504f);    // smaller than the layout was drawn for
            Fits(400f, 1080f, 380f);
        }

        private static void Fits(float w, float h, float side)
        {
            Assert.Equal(side, AirPicture.Side(w, h));
            Assert.True(side <= w && AirPicture.Top + AirPicture.Head + side <= h);
        }

        [Fact]
        public void NewPicture_TakesFramesThatStartOver()
        {
            AirPicture first = Picture();
            Assert.True(first.Add(Frame(500, 50f, 0), 1f));
            Assert.False(first.Add(Frame(1, 10f, 0), 2f)); // why the link starts a new one for every session
            AirPicture second = Picture();
            Assert.True(second.Add(Frame(1, 10f, 0), 2f));
            Assert.Equal(10f, second.Find(1).X);
        }

        [Fact]
        public void Heading_TurnsTheShortWay()
        {
            AirPicture p = Picture();
            p.Add(Frame(1, 0f, 250), 1f);   // about 352 degrees
            p.Add(Frame(2, 0f, 6), 1.1f);   // about 8 degrees
            p.Step(1.15f);
            float h = p.Find(1).Heading;
            Assert.True(h > 351f || h < 9f, "heading " + h);
        }

        [Fact]
        public void OldFrame_IsIgnored_AndUnknownAircraftWaitForTheRoster()
        {
            AirPicture p = Picture();
            p.Add(Frame(5, 50f, 0), 1f);
            Assert.False(p.Add(Frame(4, 10f, 0), 1.1f));
            var other = new AirPicture();
            Assert.True(other.Add(Frame(1, 1f, 0), 1f));
            float x, z, half;
            Assert.False(other.Bounds(out x, out z, out half));
        }

        [Fact]
        public void MissingAircraft_CountsAsDown_AndLeavesTheBounds()
        {
            AirPicture p = Picture();
            p.Add(Frame(1, 10f, 0), 1f);
            float x, z, half;
            Assert.True(p.Bounds(out x, out z, out half));
            p.Add(new AirCombatFrameMsg { Number = 2 }, 1.1f);
            Assert.Equal(AirUnitState.Destroyed, p.Find(1).State);
            Assert.False(p.Bounds(out x, out z, out half));
        }

        [Fact]
        public void StatusText_IsEmptyOnTheMap_AndNamesEveryPhase()
        {
            Assert.Null(new AirCombatStatusMsg().Text);
            foreach (AirCombatPhase p in new[] { AirCombatPhase.Deploying, AirCombatPhase.Fighting, AirCombatPhase.AutoResolve, AirCombatPhase.Result })
            {
                Assert.False(string.IsNullOrEmpty(new AirCombatStatusMsg { Phase = p }.Text));
            }
        }

        [Fact]
        public void Pack_ClampsInsteadOfWrapping()
        {
            Assert.Equal(short.MaxValue, AirCombatFrameMsg.Pack(1e9f));
            Assert.Equal(short.MinValue, AirCombatFrameMsg.Pack(-1e9f));
            Assert.Equal((short)0, AirCombatFrameMsg.Pack(float.NaN));
        }
    }
}
