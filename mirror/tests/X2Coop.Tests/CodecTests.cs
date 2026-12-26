using System;
using System.Collections.Generic;
using Xunit;
using X2Coop;
using X2Coop.Net;

namespace X2Coop.Tests
{
    /// <summary>
    /// T2.2 codec verification: every MsgType round-trips byte-identically,
    /// the envelope sessionId gate drops foreign traffic, and malformed input
    /// is rejected with a reason (never an exception). CodecSelfTest.Run() is
    /// the same code the in-game "B" hotkey executes.
    /// </summary>
    public class CodecTests
    {
        private static readonly Guid Sid = new Guid(new byte[]
        {
            0x10, 0x32, 0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE,
            0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF,
        });

        private static byte[] Round(NetMessage m, Guid expected)
        {
            byte[] wire = MsgCodec.Encode(m);
            Assert.NotNull(wire);
            Assert.True(wire.Length >= MsgCodec.EnvelopeSize);
            Assert.True(wire.Length <= Protocol.MaxMessageSize);
            Assert.Equal((byte)m.Type, wire[0]);
            Assert.True(MsgCodec.TryDecode(wire, 0, wire.Length, expected,
                out NetMessage back, out MsgCodec.DropReason drop));
            Assert.Equal(m.Type, back.Type);
            Assert.Equal(m.SessionId, back.SessionId);
            // Re-encode must reproduce the identical bytes (deterministic wire).
            byte[] wire2 = MsgCodec.Encode(back);
            Assert.Equal(wire, wire2);
            return wire;
        }

        [Fact]
        public void AllRegisteredTypes_RoundTrip_ByteIdentical()
        {
            Log.Clear();
            NetMessage[] samples = CodecSelfTest.Samples(Sid);
            Assert.Equal(MsgCodec.RegisteredCount, samples.Length);
            foreach (NetMessage m in samples)
            {
                Guid expected = m.Type == MsgType.Hello ? Guid.Empty : Sid;
                Round(m, expected);
            }
            // No warnings during a clean pass - anything logged here is a smell.
            Assert.Empty(Log.Lines);
        }

        [Fact]
        public void Popup_TextIsCutToFit_AndUnknownKindsAreRefused()
        {
            Assert.Equal("abc", ShowPopupMsg.Cut("abc", 3));
            Assert.Equal("ab", ShowPopupMsg.Cut("ab\u00e9", 3));               // two bytes do not fit in one
            Assert.Equal("a", ShowPopupMsg.Cut("a\U0001F6F8b", 4));            // never half a pair
            Assert.Equal(string.Empty, ShowPopupMsg.Cut(null, 3));
            var m = new ShowPopupMsg { SessionId = Sid, Kind = PopupKind.Text, Text = ShowPopupMsg.Cut(new string('\u00e9', 9000), ShowPopupMsg.MaxTextBytes) };
            byte[] wire = Round(m, Sid);
            wire[MsgCodec.EnvelopeSize + 4] = 9; // the kind
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid, out NetMessage back, out MsgCodec.DropReason drop));
            m.Kind = 0;
            Assert.Null(MsgCodec.Encode(m));
        }

        [Fact]
        public void Popup_PortraitStaysInsideTheGame()
        {
            Assert.True(ShowPopupMsg.SafePath("ui/portraits/chief scientist.png"));
            foreach (string path in new[] { null, "", "../../secret.png", "/etc/x.png", "C:/x.png", "a\\b.png" })
            {
                Assert.False(ShowPopupMsg.SafePath(path));
            }
        }

        [Fact]
        public void Blasts_LimitsHoldOnBothSides()
        {
            BattleBlastsMsg m = BattleBlastsMsg.Sample(Sid);
            byte[] wire = Round(m, Sid);
            Assert.True(MsgCodec.TryDecode(wire, 0, wire.Length, Sid, out NetMessage back, out MsgCodec.DropReason drop));
            BattleBlast[] got = ((BattleBlastsMsg)back).Blasts;
            Assert.Equal(4, got.Length);
            Assert.Equal(1188, got[3].Size);
            Assert.Equal("default^grenade_frag", got[0].Name);
            Assert.Equal(12500, got[0].ToZ);
            Assert.Equal("sfx/weapon/explode/grenade_frag.prefab", got[1].Prefab);
            Assert.Equal(500, got[1].Size);

            foreach (byte kind in new byte[] { 0, 5 })
            {
                byte[] odd = (byte[])wire.Clone();
                odd[MsgCodec.EnvelopeSize + 4] = kind;
                Assert.False(MsgCodec.TryDecode(odd, 0, odd.Length, Sid, out back, out drop));
                Assert.Null(MsgCodec.Encode(new BattleBlastsMsg { SessionId = Sid, Blasts = new[] { new BattleBlast { Kind = (BattleBlastKind)kind } } }));
            }
            byte[] many = (byte[])wire.Clone();
            many[MsgCodec.EnvelopeSize] = BattleBlastsMsg.MaxBlasts + 1;
            Assert.False(MsgCodec.TryDecode(many, 0, many.Length, Sid, out back, out drop));

            var full = new BattleBlast[BattleBlastsMsg.MaxBlasts];
            string most = new string('n', BattleBlastsMsg.MaxNameBytes);
            for (int i = 0; i < full.Length; i++) { full[i] = new BattleBlast { Kind = BattleBlastKind.Throw, Name = most, Prefab = most }; }
            Round(new BattleBlastsMsg { SessionId = Sid, Blasts = full }, Sid);
            full[3].Prefab = most + "n";
            Assert.Null(MsgCodec.Encode(new BattleBlastsMsg { SessionId = Sid, Blasts = full }));
            Assert.Null(MsgCodec.Encode(new BattleBlastsMsg { SessionId = Sid, Blasts = new BattleBlast[BattleBlastsMsg.MaxBlasts + 1] }));
        }

        [Fact]
        public void Blasts_PathsStayInsideTheGame()
        {
            Assert.True(BattleBlastsMsg.SafePath("sfx/gib/gib^default.prefab"));
            foreach (string path in new[] { null, "", "../../x.prefab", "/etc/x", "C:/x.prefab", "a\\b.prefab", new string('a', 257) })
            {
                Assert.False(BattleBlastsMsg.SafePath(path));
            }
        }

        [Fact]
        public void BattleTalk_LongLinesAndUnknownKindsAreRefused()
        {
            var m = new BattleTalkMsg { SessionId = Sid, Kind = TalkKind.Line, Name = "GENERAL", Text = new string('a', BattleTalkMsg.MaxTextBytes) };
            byte[] wire = Round(m, Sid);
            foreach (byte kind in new byte[] { 0, 4 })
            {
                wire[MsgCodec.EnvelopeSize] = kind;
                Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid, out NetMessage back, out MsgCodec.DropReason drop));
                Assert.Null(MsgCodec.Encode(new BattleTalkMsg { SessionId = Sid, Kind = (TalkKind)kind }));
            }
            m.Text += "a";
            Assert.Null(MsgCodec.Encode(m));
            m.Text = string.Empty;
            m.Name = new string('n', BattleTalkMsg.MaxNameBytes + 1);
            Assert.Null(MsgCodec.Encode(m));
        }

        private static BattleLine[] Lines(int n, string text)
        {
            var lines = new BattleLine[n];
            for (int i = 0; i < n; i++) { lines[i].Text = text; }
            return lines;
        }

        [Fact]
        public void BattleGoals_LimitsHoldOnBothSides()
        {
            string most = new string('a', BattleGoalsMsg.MaxTextBytes);
            var m = new BattleGoalsMsg { SessionId = Sid, Kind = BattleTextKind.Goals, Lines = Lines(BattleGoalsMsg.MaxLines, most) };
            byte[] wire = Round(m, Sid);
            Round(new BattleGoalsMsg { SessionId = Sid, Kind = BattleTextKind.Goals }, Sid); // a mission without goals
            Round(new BattleGoalsMsg { SessionId = Sid, Kind = BattleTextKind.Note, Tenths = 30, Lines = Lines(1, "Sam has panicked!") }, Sid);

            // Offsets: kind, tenths, count, then state and text of the first line.
            foreach (var bad in new[] { new[] { 0, 0 }, new[] { 0, 3 }, new[] { 0, (int)BattleTextKind.Note }, new[] { 2, BattleGoalsMsg.MaxLines + 1 }, new[] { 2, 255 }, new[] { 2, 1 }, new[] { 3, BattleLine.MaxState + 1 }, new[] { 6, 0x7F } })
            {
                byte[] odd = (byte[])wire.Clone();
                odd[MsgCodec.EnvelopeSize + bad[0]] = (byte)bad[1];
                Assert.False(MsgCodec.TryDecode(odd, 0, odd.Length, Sid, out NetMessage back, out MsgCodec.DropReason drop), "byte " + bad[0] + " = " + bad[1]);
            }

            m.Lines[3].Text += "a";
            Assert.Null(MsgCodec.Encode(m));
            m.Lines[3] = new BattleLine { State = BattleLine.MaxState + 1, Text = "a" };
            Assert.Null(MsgCodec.Encode(m));
            m.Lines = Lines(BattleGoalsMsg.MaxLines + 1, "a");
            Assert.Null(MsgCodec.Encode(m));
            m.Lines = null;
            Assert.Null(MsgCodec.Encode(m));
            foreach (int n in new[] { 0, 2 }) { Assert.Null(MsgCodec.Encode(new BattleGoalsMsg { SessionId = Sid, Kind = BattleTextKind.Note, Lines = Lines(n, "a") })); }
            Assert.Null(MsgCodec.Encode(new BattleGoalsMsg { SessionId = Sid, Lines = Lines(1, "a") }));
        }

        [Fact]
        public void BattleGoals_ArriveWithoutRichText()
        {
            var cases = new[]
            {
                new[] { "Return soldiers to dropship (3/8)", "Return soldiers to dropship (3/8)" },
                new[] { "<size=400%><color=red>Goal</color></size>", "Goal" },
                new[] { "<<b>color=red>Goal", "color=red>Goal" },
                new[] { "<color=red<b>>Goal", "color=red>Goal" },
                new[] { "\\u003Csize=400%>Goal", "/u003Csize=400%>Goal" },   // the game's text drawing would make a < of it
                new[] { "\\U0000003Cb>Goal", "/U0000003Cb>Goal" },
                new[] { "5 < 7", "5  7" },
                new[] { "a > b", "a > b" },
                new[] { "<", "" },
                new[] { "<sprite=0>", "" },
                new[] { "a\tb\0c", "a b c" },
                new[] { "1\n2\n3\n4\n5", "1\n2\n3\n4 5" },
            };
            foreach (string[] c in cases)
            {
                byte[] wire = MsgCodec.Encode(new BattleGoalsMsg { SessionId = Sid, Kind = BattleTextKind.Goals, Lines = Lines(1, c[0]) });
                Assert.True(MsgCodec.TryDecode(wire, 0, wire.Length, Sid, out NetMessage back, out MsgCodec.DropReason drop));
                Assert.Equal(c[1], ((BattleGoalsMsg)back).Lines[0].Text);
            }
            // Whatever is mixed, nothing is left that could begin a tag, and the words only get shorter.
            var rnd = new Random(20261225);
            const string parts = "<<<>>\\\\u003CbU/ =\n\r%";
            for (int i = 0; i < 20000; i++)
            {
                var raw = new char[rnd.Next(60)];
                for (int k = 0; k < raw.Length; k++) { raw[k] = parts[rnd.Next(parts.Length)]; }
                string plain = BattleGoalsMsg.Plain(new string(raw));
                Assert.True(plain.IndexOf('<') < 0 && plain.IndexOf('\\') < 0 && plain.Length <= raw.Length, new string(raw));
            }
            Assert.Equal(string.Empty, BattleGoalsMsg.Plain(null));
        }

        [Fact]
        public void SelfTest_LogsCodecOk()
        {
            Log.Clear();
            List<string> failures = CodecSelfTest.Run();
            Assert.Empty(failures);
            Assert.Contains(Log.Lines, l => l.Contains("codec ok " + MsgCodec.RegisteredCount + "/" + MsgCodec.RegisteredCount));
            Assert.Contains(Log.Lines, l => l.Contains("codec drops ok 4/4"));
        }

        [Fact]
        public void Hello_FieldsRoundTrip()
        {
            Log.Clear();
            var hello = new HelloMsg
            {
                ProtocolVersion = 1, ModVersion = "0.1.0", GameVersion = "4.28.0-GE",
                CommitHashes = new[] { "aa", "bb", "cc", "dd" },
                PlayerName = "Name Wi"+'é'+ "th-utf8",
                Packs = new[] { new PackStamp { Uid = "u", Version = "v" } },
                CampaignId = Sid,
            };
            byte[] wire = MsgCodec.Encode(hello);
            Assert.NotNull(wire);
            Assert.True(MsgCodec.TryDecode(wire, Guid.Empty, out NetMessage back));
            var h = (HelloMsg)back;
            Assert.Equal(Guid.Empty, h.SessionId);
            Assert.Equal(1, h.ProtocolVersion);
            Assert.Equal("0.1.0", h.ModVersion);
            Assert.Equal("4.28.0-GE", h.GameVersion);
            Assert.Equal(new[] { "aa", "bb", "cc", "dd" }, h.CommitHashes);
            Assert.Equal(hello.PlayerName, h.PlayerName);
            Assert.Single(h.Packs);
            Assert.Equal("u", h.Packs[0].Uid);
            Assert.Equal(Sid, h.CampaignId);
        }

        [Fact]
        public void Hello_NullCampaignId_RoundTripsAsAbsent()
        {
            Log.Clear();
            var hello = new HelloMsg { ProtocolVersion = 1, CampaignId = null };
            byte[] wire = MsgCodec.Encode(hello);
            Assert.True(MsgCodec.TryDecode(wire, Guid.Empty, out NetMessage back));
            Assert.Null(((HelloMsg)back).CampaignId);
        }

        [Fact]
        public void ForeignSessionId_DroppedAndLogged()
        {
            Log.Clear();
            byte[] wire = MsgCodec.Encode(new PingMsg { SessionId = Guid.NewGuid(), Ticks = 1 });
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.SessionMismatch, drop);
            Assert.Contains(Log.Lines, l => l.Contains("codec drop") && l.Contains("session"));
        }

        [Fact]
        public void UnknownType_DroppedAndLogged()
        {
            Log.Clear();
            byte[] wire = MsgCodec.Encode(new PingMsg { SessionId = Sid, Ticks = 1 });
            wire[0] = 0xC8; // not a registered MsgType
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.UnknownType, drop);
            Assert.Contains(Log.Lines, l => l.Contains("unknown msg-type 200"));
        }

        [Fact]
        public void TruncatedMessage_DroppedAndLogged()
        {
            Log.Clear();
            byte[] wire = MsgCodec.Encode(new PingMsg { SessionId = Sid, Ticks = 1 });
            byte[] trunc = new byte[wire.Length - 3];
            Array.Copy(wire, trunc, trunc.Length);
            Assert.False(MsgCodec.TryDecode(trunc, 0, trunc.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.Malformed, drop);
        }

        [Fact]
        public void MutatedEnumByte_DroppedAndLogged()
        {
            Log.Clear();
            byte[] wire = MsgCodec.Encode(new SessionNoticeMsg
            {
                SessionId = Sid, Notice = SessionNoticeKind.GuestJoined,
            });
            wire[wire.Length - 1] = 0xFE; // notice kind 254 is not defined
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.Malformed, drop);
            Assert.Contains(Log.Lines, l => l.Contains("codec drop"));
        }

        [Fact]
        public void TrailingBytes_DroppedAndLogged()
        {
            Log.Clear();
            byte[] wire = MsgCodec.Encode(new PingMsg { SessionId = Sid, Ticks = 1 });
            byte[] longer = new byte[wire.Length + 4];
            Array.Copy(wire, longer, wire.Length);
            Assert.False(MsgCodec.TryDecode(longer, 0, longer.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.TrailingBytes, drop);
        }

        [Fact]
        public void CorruptStringLength_DroppedNotAllocated()
        {
            Log.Clear();
            // Hello layout: [1 type][16 sid][4 protocolVer][4 modVerLen]...
            // Inflate modVer length to 1 GiB -> bound violation, no big alloc.
            var hello = new HelloMsg { ProtocolVersion = 1, ModVersion = "abc" };
            byte[] wire = MsgCodec.Encode(hello);
            int lenOffset = MsgCodec.EnvelopeSize + 4;
            wire[lenOffset] = 0xFF; wire[lenOffset + 1] = 0xFF;
            wire[lenOffset + 2] = 0xFF; wire[lenOffset + 3] = 0x3F;
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Guid.Empty,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.Malformed, drop);
        }

        [Fact]
        public void PreSession_HelloAllowed_ButPingForeignNot()
        {
            Log.Clear();
            // Pre-session (expected = Empty): Hello{Empty} decodes.
            byte[] hello = MsgCodec.Encode(new HelloMsg { ProtocolVersion = 1 });
            Assert.True(MsgCodec.TryDecode(hello, Guid.Empty, out NetMessage m));
            Assert.IsType<HelloMsg>(m);
            // But a Ping{Empty} also decodes (matches expected) while a
            // Ping{foreign} does not.
            byte[] pingEmpty = MsgCodec.Encode(new PingMsg { SessionId = Guid.Empty, Ticks = 5 });
            Assert.True(MsgCodec.TryDecode(pingEmpty, Guid.Empty, out _));
            byte[] pingOther = MsgCodec.Encode(new PingMsg { SessionId = Sid, Ticks = 5 });
            Assert.False(MsgCodec.TryDecode(pingOther, Guid.Empty, out _));
        }

        [Fact]
        public void HelloAck_CarriesAssignedSession_PreSession()
        {
            Log.Clear();
            // Guest expecting Empty may decode an accept carrying the new id.
            byte[] ack = MsgCodec.Encode(new HelloAckMsg
            {
                SessionId = Sid, Accepted = true,
            });
            Assert.True(MsgCodec.TryDecode(ack, Guid.Empty, out NetMessage m));
            Assert.Equal(Sid, m.SessionId);
            Assert.True(((HelloAckMsg)m).Accepted);
        }

        [Fact]
        public void Encode_OversizeChunk_Fails()
        {
            Log.Clear();
            var big = new SaveChunkMsg
            {
                SessionId = Sid, Offset = 0,
                Data = new byte[WireLimits.MaxChunkBytes + 1], // 64 KiB + 1
            };
            Assert.Null(MsgCodec.Encode(big));
            Assert.Contains(Log.Lines, l => l.Contains("codec encode failed"));
        }

        [Fact]
        public void Encode_OversizeString_Fails()
        {
            Log.Clear();
            var hello = new HelloMsg
            {
                ProtocolVersion = 1,
                PlayerName = new string('x', WireLimits.MaxPlayerNameBytes + 1),
            };
            Assert.Null(MsgCodec.Encode(hello));
        }

        [Fact]
        public void MaxChunk_RoundTrips_UnderMessageCap()
        {
            Log.Clear();
            var chunk = new SaveChunkMsg
            {
                SessionId = Sid, Offset = 0,
                Data = new byte[WireLimits.MaxChunkBytes], // exactly 64 KiB
            };
            new Random(1234).NextBytes(chunk.Data);
            byte[] wire = Round(chunk, Sid);
            Assert.True(wire.Length <= Protocol.MaxMessageSize);
            Assert.True(MsgCodec.TryDecode(wire, Sid, out NetMessage back));
            Assert.Equal(chunk.Data, ((SaveChunkMsg)back).Data);
        }

        [Fact]
        public void ChannelMap_SaveOnChannel1_RestOnControl()
        {
            Assert.Equal(Protocol.ChannelSave, MsgCodec.ChannelFor(MsgType.SaveOffer));
            Assert.Equal(Protocol.ChannelSave, MsgCodec.ChannelFor(MsgType.SaveChunk));
            Assert.Equal(Protocol.ChannelControl, MsgCodec.ChannelFor(MsgType.StateDelta));
            Assert.Equal(Protocol.ChannelControl, MsgCodec.ChannelFor(MsgType.Ping));
            // T5.2: PosDelta is the only non-control/non-save channel - the
            // latest-state lane (Protocol.ChannelPos, unordered delivery).
            Assert.Equal(Protocol.ChannelPos, MsgCodec.ChannelFor(MsgType.PosDelta));
            Assert.Equal(FlyingWormConsole3.LiteNetLib.DeliveryMethod.ReliableUnordered,
                MsgCodec.DeliveryFor(MsgType.PosDelta));
            // The air combat picture is lossy on purpose, in its own lane; its status is not.
            Assert.Equal(Protocol.ChannelPos, MsgCodec.ChannelFor(MsgType.AirCombatFrame));
            Assert.Equal(FlyingWormConsole3.LiteNetLib.DeliveryMethod.Sequenced,
                MsgCodec.DeliveryFor(MsgType.AirCombatFrame));
            Assert.Equal(Protocol.ChannelControl, MsgCodec.ChannelFor(MsgType.AirCombatStatus));
            foreach (MsgType t in MsgCodec.RegisteredTypes)
            {
                if (t == MsgType.PosDelta || t == MsgType.AirCombatFrame) { continue; }
                Assert.Equal(FlyingWormConsole3.LiteNetLib.DeliveryMethod.ReliableOrdered,
                    MsgCodec.DeliveryFor(t));
            }
        }

        [Fact]
        public void WireZip_RoundTrips_AndRefusesDamage()
        {
            var ops = new DeltaOp[50];
            for (int i = 0; i < ops.Length; i++)
            {
                ops[i] = new DeltaOp { EntityId = i, Kind = DeltaOpKind.SetComponent,
                    ComponentType = "Xenonauts.Strategy.Components.TestComponent", Payload = new byte[40] };
            }
            byte[] plain = MsgCodec.Encode(new StateDeltaMsg { SessionId = Sid, Seq = 7, Ops = ops });
            byte[] wire = WireZip.Pack(plain);
            Assert.True(wire.Length * 4 < plain.Length);
            Assert.True(WireZip.IsPacked(wire));
            Assert.False(WireZip.IsPacked(plain));
            Assert.Equal(plain, WireZip.Unpack(wire));
            byte[] small = MsgCodec.Encode(new PingMsg { SessionId = Sid, Ticks = 1 });
            Assert.True(ReferenceEquals(small, WireZip.Pack(small)));
            for (int cut = 1; cut < wire.Length - 5; cut += 7)
            {
                var part = new byte[wire.Length - cut];
                System.Array.Copy(wire, part, part.Length);
                Assert.True(WireZip.Unpack(part) == null);
            }
            wire[4] = 0x7F; // claims an absurd length
            Assert.True(WireZip.Unpack(wire) == null);
        }

        [Fact]
        public void Zip_AHostTakesOnlyWhatAGuestCanSend()
        {
            byte[] report = MsgCodec.Encode(new DriftReportMsg { SessionId = Sid, Data = new int[WireLimits.MaxDriftInts] });
            Assert.True(report.Length <= Protocol.MaxFromGuest);
            Assert.Equal(report, WireZip.Unpack(WireZip.Pack(report), Protocol.MaxFromGuest));
            var bomb = new byte[Protocol.MaxMessageSize]; // about 1 KB on the wire
            bomb[0] = (byte)MsgType.StateDelta;
            byte[] wire = WireZip.Pack(bomb);
            Assert.True(wire.Length < 2048);
            Assert.True(WireZip.Unpack(wire, Protocol.MaxFromGuest) == null);
            Assert.Equal(bomb, WireZip.Unpack(wire)); // from a host it is fine
        }

        [Fact]
        public void PcName_TheIPv4AddressIsDialled()
        {
            System.Net.IPAddress six = System.Net.IPAddress.Parse("fe80::1"), home = System.Net.IPAddress.Parse("192.168.1.20"),
                open = System.Net.IPAddress.Parse("8.8.8.8");
            Assert.Equal(home, PeerFilter.Pick(new[] { six, open, home }));
            Assert.Null(PeerFilter.Pick(new[] { six, open }));
            Assert.Null(PeerFilter.Pick(new System.Net.IPAddress[0]));
        }

        [Fact]
        public void ResyncReq_ManualRequest_RoundTrips_PinWireValue()
        {
            Log.Clear();
            // T3.6 enum extension: ManualRequest = 5. Pin the literal wire
            // byte so a bound/value regression fails here, not in-game.
            var req = new ResyncReqMsg
            {
                SessionId = Sid,
                Reason = ResyncReason.ManualRequest,
                Detail = "periodic resyncMinutes=0.25",
            };
            byte[] wire = Round(req, Sid);
            Assert.Equal(5, wire[MsgCodec.EnvelopeSize]); // body[0] = reason
            Assert.True(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out NetMessage back, out _));
            var decoded = (ResyncReqMsg)back;
            Assert.Equal(ResyncReason.ManualRequest, decoded.Reason);
            Assert.Equal(req.Detail, decoded.Detail);
            // And the upper bound itself: 6 must not silently decode.
            wire[MsgCodec.EnvelopeSize] = 6;
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.Malformed, drop);
        }

        [Fact]
        public void SessionNotice_GuestMirrorLost_RoundTrips_PinWireValue()
        {
            Log.Clear();
            // T3.6 enum extension: GuestMirrorLost = 7 (mirror world died
            // mid-session). Same pin: literal byte + bound regression.
            var msg = new SessionNoticeMsg
            {
                SessionId = Sid, Notice = SessionNoticeKind.GuestMirrorLost,
            };
            byte[] wire = Round(msg, Sid);
            Assert.Equal(7, wire[MsgCodec.EnvelopeSize]); // body[0] = kind
            Assert.True(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out NetMessage back, out _));
            Assert.Equal(SessionNoticeKind.GuestMirrorLost,
                ((SessionNoticeMsg)back).Notice);
            wire[MsgCodec.EnvelopeSize] = 8;
            Assert.False(MsgCodec.TryDecode(wire, 0, wire.Length, Sid,
                out _, out MsgCodec.DropReason drop));
            Assert.Equal(MsgCodec.DropReason.Malformed, drop);
        }
    }
}
