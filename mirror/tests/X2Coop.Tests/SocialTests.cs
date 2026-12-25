using System;
using System.Linq;
using FlyingWormConsole3.LiteNetLib.Utils;
using Xunit;
using X2Coop.Net;
using X2Coop.Social;

namespace X2Coop.Tests
{
    /// <summary>Limits of pings and chat: length, characters, rate, map edges, typing guard, and no text in the log.</summary>
    public class SocialTests
    {
        [Fact]
        public void Clean_KeepsOrdinaryText()
        {
            Assert.Equal("UFO over Caf\u00e9 \u4e2d\u6587 \U0001F6F8!", SocialRules.Clean("UFO over Caf\u00e9 \u4e2d\u6587 \U0001F6F8!"));
        }

        [Fact]
        public void Clean_MakesOnePlainLine()
        {
            Assert.Equal("a b c", SocialRules.Clean("  a\r\n\tb   c \n"));
            Assert.Equal("abc", SocialRules.Clean("a\0b\u0007c\u001b"));
            Assert.Equal("abcd", SocialRules.Clean("a\u202eb\u200bc\ufeff\u2066d")); // direction and zero-width
            Assert.Equal("ab", SocialRules.Clean("a\ue000b\ud800"));                 // private use, broken pair
            Assert.Equal("ab", SocialRules.Clean("a\udc00b"));
        }

        [Fact]
        public void Clean_EmptyStaysEmpty()
        {
            Assert.Equal(string.Empty, SocialRules.Clean(null));
            Assert.Equal(string.Empty, SocialRules.Clean(" \t\r\n\u200b "));
        }

        [Fact]
        public void Clean_CutsAtTheLimitWithoutSplittingAPair()
        {
            Assert.Equal(SocialRules.MaxChatChars, SocialRules.Clean(new string('x', 5000)).Length);
            string s = SocialRules.Clean(new string('x', SocialRules.MaxChatChars - 1) + "\U0001F6F8");
            Assert.Equal(SocialRules.MaxChatChars - 1, s.Length);
            Assert.False(char.IsSurrogate(s[s.Length - 1]));
        }

        [Fact]
        public void Clean_LongestTextFitsTheWire()
        {
            string s = SocialRules.Clean(new string('\u4e2d', 500));
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(s) <= SocialRules.MaxChatBytes);
            Assert.NotNull(MsgCodec.Encode(new ChatLineMsg { SessionId = Guid.NewGuid(), Text = s }));
        }

        [Fact]
        public void Chat_RefusesEmptyAndTooLong()
        {
            Guid id = Guid.NewGuid();
            Assert.Null(MsgCodec.Encode(new ChatLineMsg { SessionId = id, Text = string.Empty }));
            Assert.Null(MsgCodec.Encode(new ChatLineMsg { SessionId = id, Text = new string('x', SocialRules.MaxChatChars + 1) }));
            Assert.False(Decodes(id, MsgType.ChatLine, w => w.Put(new string('x', SocialRules.MaxChatChars + 1))));
            Assert.False(Decodes(id, MsgType.ChatLine, w => w.Put(new string('\u4e2d', 1000))));
            Assert.False(Decodes(id, MsgType.ChatLine, w => w.Put(string.Empty)));
            Assert.True(Decodes(id, MsgType.ChatLine, w => w.Put("ok")));
        }

        [Fact]
        public void Chat_TextIsNeverLogged()
        {
            Log.Clear();
            Guid id = Guid.NewGuid();
            const string secret = "meet at the secret base";
            Assert.True(Decodes(id, MsgType.ChatLine, w => w.Put(secret)));
            Decodes(id, MsgType.ChatLine, w => w.Put(secret + new string('x', 200)));
            Decodes(Guid.NewGuid(), MsgType.ChatLine, w => { w.Put(secret); w.Put((byte)1); });
            MsgCodec.Encode(new ChatLineMsg { SessionId = id, Text = secret + new string('x', 200) });
            Assert.False(Log.Lines.Any(l => l.Contains("secret")));
        }

        [Fact]
        public void Ping_RefusesPointsOffTheMap()
        {
            Guid id = Guid.NewGuid();
            Assert.Null(MsgCodec.Encode(new MapPingMsg { SessionId = id, StepX = -1 }));
            Assert.Null(MsgCodec.Encode(new MapPingMsg { SessionId = id, StepY = SocialRules.MaxStepY + 1 }));
            Assert.True(Decodes(id, MsgType.MapPing, w => { w.Put((ushort)SocialRules.MaxStepX); w.Put((ushort)SocialRules.MaxStepY); }));
            Assert.False(Decodes(id, MsgType.MapPing, w => { w.Put((ushort)(SocialRules.MaxStepX + 1)); w.Put((ushort)0); }));
            Assert.False(Decodes(id, MsgType.MapPing, w => { w.Put((ushort)0); w.Put(ushort.MaxValue); }));
        }

        [Fact]
        public void Rename_KeepsLettersOfAnyLanguage_AndNothingThatDraws()
        {
            Assert.Equal("Sam O'Neil-Ray", Orders.RenameOrderMsg.Clean("  Sam   O'Neil-Ray "));
            Assert.Equal("Łukasz 2", Orders.RenameOrderMsg.Clean("Łukasz\n 2"));
            Assert.Equal("size99Big", Orders.RenameOrderMsg.Clean("<size=99>Big"));
            Assert.Equal(string.Empty, Orders.RenameOrderMsg.Clean(" \t<>"));
            Assert.Equal(Orders.RenameOrderMsg.MostChars, Orders.RenameOrderMsg.Clean(new string('x', 500)).Length);
            Guid id = Guid.NewGuid();
            Assert.Null(MsgCodec.Encode(new Orders.RenameOrderMsg { SessionId = id, Soldier = 3 }));
            Assert.Null(MsgCodec.Encode(new Orders.RenameOrderMsg { SessionId = id, Soldier = -1, Name = "x" }));
            Assert.NotNull(MsgCodec.Encode(new Orders.RenameOrderMsg { SessionId = id, Soldier = 3, Name = new string('Ł', 40) }));
        }

        [Fact]
        public void BattlePing_RefusesPlacesNoBoardHas()
        {
            Guid id = Guid.NewGuid();
            Assert.NotNull(MsgCodec.Encode(new BattlePingMsg { SessionId = id, Floor = 3, I = 120, J = 7 }));
            Assert.Null(MsgCodec.Encode(new BattlePingMsg { SessionId = id, Floor = -1 }));
            Assert.Null(MsgCodec.Encode(new BattlePingMsg { SessionId = id, I = BattlePingMsg.MostSlots }));
            Assert.True(Decodes(id, MsgType.BattlePing, w => { w.Put((ushort)0); w.Put((ushort)5); w.Put((ushort)6); }));
            Assert.False(Decodes(id, MsgType.BattlePing, w => { w.Put((ushort)BattlePingMsg.MostFloors); w.Put((ushort)5); w.Put((ushort)6); }));
            Assert.False(Decodes(id, MsgType.BattlePing, w => { w.Put((ushort)0); w.Put((ushort)5); w.Put(ushort.MaxValue); }));
        }

        [Fact]
        public void ToSteps_WrapsSidewaysOnly()
        {
            int x, y;
            Assert.True(SocialRules.ToSteps(-10f, 500f, out x, out y));
            Assert.Equal(19100, x);
            Assert.Equal(5000, y);
            Assert.True(SocialRules.ToSteps(1920f * 3f + 12.34f, 0f, out x, out y));
            Assert.Equal(123, x);
            Assert.True(SocialRules.ToSteps(1919.99f, 1080f, out x, out y));
            Assert.Equal(0, x);
            Assert.False(SocialRules.ToSteps(5f, -0.1f, out x, out y));
            Assert.False(SocialRules.ToSteps(5f, 1080.1f, out x, out y));
            Assert.False(SocialRules.ToSteps(float.NaN, 5f, out x, out y));
            Assert.False(SocialRules.ToSteps(float.PositiveInfinity, 5f, out x, out y));
            Assert.False(SocialRules.ToSteps(5f, float.NaN, out x, out y));
        }

        [Fact]
        public void NearestCopy_StaysWithinHalfAMap()
        {
            Assert.Equal(1930f, SocialRules.NearestCopy(10f, 1900f));
            Assert.Equal(-20f, SocialRules.NearestCopy(1900f, 10f));
            Assert.Equal(960f, SocialRules.NearestCopy(960f, 960f));
            for (float camera = -4000f; camera < 6000f; camera += 137f)
            {
                Assert.True(Math.Abs(SocialRules.NearestCopy(700f, camera) - camera) <= 960.01f);
            }
        }

        [Fact]
        public void RateGate_BurstThenSteady()
        {
            var g = new RateGate(4, 1f);
            Assert.Equal(4, Enumerable.Range(0, 50).Count(i => g.Take(100f)));
            Assert.False(g.Take(100.5f));
            Assert.True(g.Take(101.1f));
            Assert.False(g.Take(101.2f));
            Assert.Equal(4, Enumerable.Range(0, 50).Count(i => g.Take(9999f))); // a long rest never saves up more
            g.Reset();
            Assert.True(g.Take(0f)); // a clock that went back does not lock the gate
        }

        [Fact]
        public void ChatLog_KeepsTheNewest()
        {
            var log = new ChatLog();
            for (int i = 0; i < 100; i++) { log.Add(Speaker.Host, i.ToString(), i); }
            Assert.Equal(ChatLog.Keep, log.Lines.Count);
            Assert.Equal("99", log.Lines[ChatLog.Keep - 1].Text);
        }

        [Fact]
        public void TypingGuard_BlocksUntilTheClosingKeyIsUp()
        {
            var g = new TypingGuard();
            Assert.False(g.Blocking);
            g.Start();
            Assert.True(g.Blocking);
            g.Tick(true);
            Assert.False(g.Armed); // Enter still down from opening: must not send
            g.Tick(false);
            Assert.True(g.Armed);
            g.Stop();
            Assert.False(g.Open);
            for (int i = 0; i < 10; i++) { g.Tick(true); Assert.True(g.Blocking); }
            g.Tick(false);
            Assert.True(g.Blocking); // the frame the game sees the key come up
            g.Tick(false);
            Assert.False(g.Blocking);
        }

        private static bool Decodes(Guid session, MsgType type, Action<NetDataWriter> body)
        {
            var w = new NetDataWriter();
            w.Put((byte)type);
            w.Put(session.ToByteArray());
            body(w);
            NetMessage msg;
            MsgCodec.DropReason drop;
            return MsgCodec.TryDecode(w.CopyData(), 0, w.Length, session, out msg, out drop);
        }
    }
}
