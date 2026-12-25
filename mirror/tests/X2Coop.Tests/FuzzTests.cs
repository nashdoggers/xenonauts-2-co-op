// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FullSerializer;
using X2Coop.Net;
using X2Coop.Replication;
using X2Coop.Session;
using Xunit;

namespace X2Coop.Tests
{
    /// <summary>
    /// Broken and hostile input: every message type cut, stretched and scrambled, sent by the wrong
    /// side or the wrong peer, plus hostile saves and component data. Seeds are fixed, so a failure repeats.
    /// </summary>
    public class FuzzTests
    {
        private static readonly Guid Sid = new Guid("76543210-ba98-fedc-0123-456789abcdef");
        private static readonly Guid Other = new Guid("11111111-2222-3333-4444-555555555555");

        private static Guid Expect(NetMessage m) { return m.SessionId; }

        private static bool Decode(byte[] wire, Guid expected, out NetMessage msg)
        {
            MsgCodec.DropReason why;
            return MsgCodec.TryDecode(wire, 0, wire.Length, expected, out msg, out why);
        }

        /// <summary>Decode something hostile: no exception, and no more memory than the bytes sent can explain.</summary>
        private static bool Survives(byte[] wire, Guid expected)
        {
            AppDomain.MonitoringIsEnabled = true;
            long before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            NetMessage msg;
            bool ok = Decode(wire, expected, out msg);
            long used = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - before;
            long limit = 512 * 1024 + 40L * wire.Length;
            if (used >= limit)
            {
                // The counter moves in steps of about 500 KB and can charge earlier garbage to this decode. The average of many cannot be fooled.
                const int Again = 32;
                before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
                NetMessage same;
                for (int i = 0; i < Again; i++) { Decode(wire, expected, out same); }
                used = (AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - before) / Again;
            }
            Assert.True(used < limit, "decode of " + wire.Length + " bytes allocated " + used);
            Assert.Equal(ok, msg != null);
            return ok;
        }

        // ---- wire ----------------------------------------------------------------

        [Fact]
        public void EveryMessageType_CutAtEveryLength_IsRefused()
        {
            foreach (NetMessage m in CodecSelfTest.Samples(Sid))
            {
                byte[] wire = MsgCodec.Encode(m);
                for (int n = 0; n < wire.Length; n += wire.Length > 4096 ? 37 : 1)
                {
                    Assert.False(Survives(wire.Take(n).ToArray(), Expect(m)), m.Type + " cut to " + n);
                }
            }
        }

        [Fact]
        public void EveryMessageType_WithExtraBytes_IsRefused()
        {
            foreach (NetMessage m in CodecSelfTest.Samples(Sid))
            {
                byte[] wire = MsgCodec.Encode(m);
                Assert.False(Survives(wire.Concat(new byte[] { 0 }).ToArray(), Expect(m)), m.Type + " +1");
                Assert.False(Survives(wire.Concat(wire).ToArray(), Expect(m)), m.Type + " doubled");
            }
        }

        [Fact]
        public void EveryMessageType_NegativeAndHugeCounts_AreSafe()
        {
            byte[][] values =
            {
                new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, new byte[] { 0, 0, 0, 0x80 }, new byte[] { 0xFF, 0xFF, 0xFF, 0x7F },
                new byte[] { 0, 0, 0, 0x40 }, new byte[] { 0xFF, 0xFF }, new byte[] { 0xFF, 0x7F }, new byte[] { 0, 0 },
            };
            foreach (NetMessage m in CodecSelfTest.Samples(Sid))
            {
                byte[] good = MsgCodec.Encode(m);
                int end = Math.Min(good.Length, 700);
                for (int at = MsgCodec.EnvelopeSize; at < end; at++)
                {
                    foreach (byte[] v in values)
                    {
                        if (at + v.Length > good.Length) { continue; }
                        byte[] wire = (byte[])good.Clone();
                        Buffer.BlockCopy(v, 0, wire, at, v.Length);
                        Survives(wire, Expect(m));
                    }
                }
            }
        }

        [Fact]
        public void EveryMessageType_RandomDamageAndBadUtf8_AreSafe()
        {
            var rnd = new Random(20261222);
            NetMessage[] samples = CodecSelfTest.Samples(Sid);
            byte[] bad = { 0xFF, 0xC0, 0x80, 0xED, 0xF8 }; // never valid in UTF-8 on their own
            for (int i = 0; i < 20000; i++)
            {
                NetMessage m = samples[i % samples.Length];
                byte[] wire = MsgCodec.Encode(m);
                int edits = 1 + rnd.Next(6);
                for (int e = 0; e < edits; e++)
                {
                    int at = MsgCodec.EnvelopeSize + rnd.Next(Math.Max(1, wire.Length - MsgCodec.EnvelopeSize));
                    if (at >= wire.Length) { continue; }
                    wire[at] = rnd.Next(2) == 0 ? (byte)rnd.Next(256) : bad[rnd.Next(bad.Length)];
                }
                Survives(wire, Expect(m));
            }
            for (int i = 0; i < 20000; i++)
            {
                var junk = new byte[rnd.Next(400)];
                rnd.NextBytes(junk);
                if (junk.Length > 0) { junk[0] = (byte)rnd.Next(40); }
                Survives(junk, i % 2 == 0 ? Guid.Empty : Sid);
            }
        }

        [Fact]
        public void OversizedMessage_IsRefused()
        {
            byte[] wire = MsgCodec.Encode(new PingMsg { SessionId = Sid, Ticks = 1 });
            var big = new byte[Protocol.MaxMessageSize + 1];
            Buffer.BlockCopy(wire, 0, big, 0, wire.Length);
            Assert.False(Survives(big, Sid));
        }

        [Fact]
        public void WrongSession_IsRefusedForEveryType()
        {
            foreach (NetMessage m in CodecSelfTest.Samples(Sid))
            {
                NetMessage msg;
                if (m.SessionId == Guid.Empty) { continue; } // sent before a session exists
                Assert.False(Decode(MsgCodec.Encode(m), Other, out msg), m.Type.ToString());
            }
        }

        // ---- who may send what -----------------------------------------------------

        [Fact]
        public void EveryMessageType_HasASenderRule()
        {
            foreach (MsgType t in Enum.GetValues(typeof(MsgType)))
            {
                Assert.True(MsgRules.SentBy(t) != MsgRules.Sender.Unknown,
                    "add " + t + " to MsgRules.SentBy, or it is refused in the game");
            }
        }

        [Fact]
        public void WrongDirection_IsRefusedForEveryType()
        {
            foreach (NetMessage m in CodecSelfTest.Samples(Sid))
            {
                MsgRules.Sender by = MsgRules.SentBy(m.Type);
                if (by == MsgRules.Sender.Both) { continue; }
                bool guestSends = by == MsgRules.Sender.Guest;
                Assert.Null(MsgRules.Refuse(guestSends, 3, 3, Sid, m));
                Assert.NotNull(MsgRules.Refuse(!guestSends, 3, 3, Sid, m));
            }
        }

        [Fact]
        public void OnlyTheAcceptedPlayer_IsHeard_AndOnlyInASession()
        {
            foreach (NetMessage m in CodecSelfTest.Samples(Sid))
            {
                bool free = m.Type == MsgType.Hello || m.Type == MsgRules.SeatClaim || m.Type == MsgType.Ping || m.Type == MsgType.Pong;
                foreach (bool host in new[] { true, false })
                {
                    if (MsgRules.Refuse(host, 3, 3, Sid, m) != null) { continue; } // wrong direction
                    Assert.Equal(free, MsgRules.Refuse(host, 4, 3, Sid, m) == null);   // a second peer
                    Assert.Equal(free, MsgRules.Refuse(host, 4, -1, Sid, m) == null);  // nobody accepted yet
                    bool early = free || m.Type == MsgType.HelloAck
                        || (m is SessionNoticeMsg && ((SessionNoticeMsg)m).Notice == SessionNoticeKind.HostEnded);
                    Assert.Equal(early, MsgRules.Refuse(host, 3, 3, Guid.Empty, m) == null);
                }
            }
        }

        [Fact]
        public void Host_IgnoresASessionOrAnEndingSentToIt()
        {
            Assert.NotNull(MsgRules.Refuse(true, 3, 3, Guid.Empty, new HelloAckMsg { SessionId = Other, Accepted = true }));
            foreach (SessionNoticeKind k in Enum.GetValues(typeof(SessionNoticeKind)))
            {
                var n = new SessionNoticeMsg { SessionId = Sid, Notice = k };
                Assert.Equal(k == SessionNoticeKind.GuestMirrorLost, MsgRules.Refuse(true, 3, 3, Sid, n) == null);
                Assert.Equal(k != SessionNoticeKind.GuestMirrorLost, MsgRules.Refuse(false, 3, 3, Sid, n) == null);
            }
            Assert.NotNull(MsgRules.Refuse(false, 3, 3, Guid.Empty, new HelloAckMsg { SessionId = Guid.Empty, Accepted = true }));
        }

        [Fact]
        public void OneGuestSeat_NeverChangesHandsWhileHeld()
        {
            Assert.Equal(GuestSeat.Answer.Free, GuestSeat.Ask(-1, 7, Guid.Empty));
            for (int i = 0; i < 50; i++) { Assert.Equal(GuestSeat.Answer.SameGuest, GuestSeat.Ask(7, 7, Sid)); } // repeated Hello
            var rnd = new Random(7);
            int holder = -1;
            for (int i = 0; i < 5000; i++)
            {
                int peer = rnd.Next(6);
                if (rnd.Next(20) == 0) { holder = -1; continue; } // the guest left
                GuestSeat.Answer a = GuestSeat.Ask(holder, peer, holder < 0 ? Guid.Empty : Sid);
                Assert.Equal(holder < 0, a == GuestSeat.Answer.Free);
                Assert.Equal(holder >= 0 && peer != holder, a == GuestSeat.Answer.Full);
                if (a == GuestSeat.Answer.Free) { holder = peer; }
            }
        }

        [Fact]
        public void AskingForTheSaveAgainAndAgain_IsLimited()
        {
            var r = new GuestSeat.SaveRequests();
            int ok = 0;
            for (int ms = 0; ms < 60000; ms += 10) { if (r.Allow(ms)) { ok++; } }
            Assert.Equal(GuestSeat.SaveRequests.Max, ok);
            Assert.True(r.Allow(60000 + 10), "allowed again later");
        }

        // ---- save stream -------------------------------------------------------------

        private static byte[] Sha(byte[] b) { using (SHA256 h = SHA256.Create()) { return h.ComputeHash(b); } }

        private static byte[] Bytes(int n) { var b = new byte[n]; new Random(n).NextBytes(b); return b; }

        [Fact]
        public void SaveOffer_AbsurdSizesAreRefused_AndASizeAloneCostsNoMemory()
        {
            foreach (long n in new[] { 0L, -1L, long.MinValue, long.MaxValue, int.MaxValue, SaveAssembly.MaxBytes + 1 })
            {
                Assert.NotNull(SaveAssembly.RefuseOffer(n, new byte[32]));
            }
            Assert.NotNull(SaveAssembly.RefuseOffer(10, null));
            Assert.NotNull(SaveAssembly.RefuseOffer(10, new byte[31]));
            AppDomain.MonitoringIsEnabled = true;
            long before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            for (int i = 0; i < 20; i++) { new SaveAssembly(SaveAssembly.MaxBytes, new byte[32]); }
            Assert.True(AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - before < 16L * 1024 * 1024);
        }

        [Fact]
        public void SaveChunks_OnlyTheNextPieceIsTaken()
        {
            byte[] file = Bytes(1000), hash;
            var a = new SaveAssembly(1000, Sha(file));
            Assert.False(a.Add(100, file.Skip(100).Take(100).ToArray()), "gap");
            Assert.False(a.Add(-1, new byte[10]), "negative");
            Assert.False(a.Add(long.MaxValue - 5, new byte[10]), "overflow");
            Assert.False(a.Add(0, new byte[1001]), "too long");
            Assert.False(a.Add(0, new byte[0]), "empty");
            Assert.True(a.Add(0, file.Take(600).ToArray()));
            Assert.False(a.Add(0, file.Take(600).ToArray()), "repeat");
            Assert.False(a.Add(600, new byte[401]), "past the end");
            Assert.Null(a.Finish(out hash));
            Assert.True(a.Add(600, file.Skip(600).ToArray()));
            Assert.Equal(file, a.Finish(out hash));
        }

        [Fact]
        public void SaveWithTheWrongHash_IsNotReturned()
        {
            byte[] file = Bytes(500), wrong = Sha(file), hash;
            wrong[31] ^= 1;
            var a = new SaveAssembly(500, wrong);
            Assert.True(a.Add(0, file));
            Assert.Null(a.Finish(out hash));
        }

        [Fact]
        public void HostileCampaignNames_StayInTheGuestFolder()
        {
            string dir = Path.Combine(Path.GetTempPath(), "x2coop_guest");
            foreach (string name in new[] { "..", "../../evil", "..\\..\\evil", "C:\\Windows\\evil", "\\\\server\\share\\x", "a:b",
                "/etc/x", "CON", "nul.txt", ".", "  ", "x\0y", new string('.', 300), "a/../../b", "name\r\nline", "\u202Egpj" })
            {
                string file = SaveFileNamer.Stem(Guid.Empty, name, Sid) + "-1.json";
                Assert.True(SaveFileNamer.Inside(dir, Path.Combine(dir, file)), name);
            }
            Assert.False(SaveFileNamer.Inside(dir, Path.Combine(dir, "..", "x.json")));
            Assert.False(SaveFileNamer.Inside(dir, Path.Combine(dir, "sub", "x.json")));
        }

        // ---- types named by the host -----------------------------------------------------

        [Fact]
        public void TypeGate_RefusesEverythingOutsideTheGamesData()
        {
            Func<Type, bool> was = TypeGate.Indexed;
            try
            {
                TypeGate.Indexed = t => true; // even if the game's own index listed them
                foreach (Type t in new[]
                {
                    typeof(System.Diagnostics.Process), typeof(FileStream), typeof(FileInfo), typeof(Action), typeof(Func<string, bool>),
                    typeof(System.Reflection.MethodInfo), typeof(WeakReference), typeof(List<FileInfo>), typeof(Dictionary<string, Action>),
                    typeof(FileInfo[]), typeof(List<>), typeof(System.Net.WebClient), typeof(AppDomain), typeof(Exception),
                })
                {
                    Assert.False(TypeGate.Allowed(t), t.FullName);
                }
                foreach (string n in new[] { "Common.Content.Descriptors.FileDescriptor", "Common.Content.FileDirectoryDescriptor",
                    "Common.Content.AssetDirectoryDescriptor" })
                {
                    Type t = typeof(Artitas.World).Assembly.GetType(n);
                    Assert.NotNull(t);
                    Assert.False(TypeGate.Allowed(t), n);
                }
            }
            finally { TypeGate.Indexed = was; }
        }

        [Fact]
        public void TypeGate_AllowsPlainData_AndOnlyComponentsOnEntities()
        {
            foreach (Type t in new[] { typeof(int), typeof(string), typeof(int[]), typeof(List<string>), typeof(Dictionary<string, List<float>>),
                typeof(DateTime), typeof(DayOfWeek).IsEnum ? typeof(float?) : null })
            {
                Assert.True(TypeGate.Allowed(t), t.FullName);
            }
            // Real component types do not load in this test host; the game run covers them.
            Assert.False(TypeGate.Component(typeof(string), false), "not a component");
            Assert.False(TypeGate.Component(typeof(Artitas.IComponent), false), "abstract");
            Assert.False(TypeGate.Component(null, false));
        }

        [Fact]
        public void TypeNames_NeverDenyATypeThatExists()
        {
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = a.GetTypes(); } catch { continue; }
                foreach (Type t in types)
                {
                    string name;
                    try { name = t.FullName; } catch { continue; }
                    if (name == null || !SaveGate.LooksLikeType(name)) { continue; }
                    Assert.True(TypeNames.MayExist(name), name);
                    Type byName = null;
                    try { byName = a.GetType(name, false); } catch { continue; } // the serializer gives up on these as well
                    Assert.True(byName != null, "only a search of all types finds " + name);
                }
            }
            Assert.True(TypeNames.MayExist(typeof(System.Collections.Generic.Dictionary<string, Artitas.World>).FullName));
            Assert.Same(typeof(Artitas.World), TypeNames.Find("Artitas.World"));
            Assert.Same(typeof(File), TypeNames.Find("System.IO.File"));
            Assert.Null(TypeNames.Find("Artitas.NoSuchThing"));
            Assert.False(TypeNames.MayExist("effects.[0].Value"));
            Assert.False(TypeNames.MayExist("selector.Player"));
        }

        [Fact]
        public void TypeGate_StoredCallsMayOnlyNameStrategyCode()
        {
            System.Reflection.Assembly game = typeof(Artitas.World).Assembly;
            Assert.True(TypeGate.MethodOwner(game.GetType("Xenonauts.Strategy.Systems.MissionCompleteRequestSystem")));
            Type mind = game.GetType("Xenonauts.GroundCombat.Abilities.MindControlAbility");
            Assert.NotNull(mind);
            Assert.True(TypeGate.MethodOwner(mind)); // a battle stores a running mind control
            Type other = game.GetType("Xenonauts.GroundCombat.Abilities.MindControlAttackAbility");
            Assert.NotNull(other);
            Assert.False(TypeGate.MethodOwner(other));
            Assert.False(TypeGate.MethodOwner(typeof(System.Diagnostics.Process)));
            Assert.False(TypeGate.MethodOwner(typeof(File)));
            Assert.False(TypeGate.MethodOwner(typeof(Artitas.World)));
            Assert.False(TypeGate.MethodOwner(null));
        }

        [Fact]
        public void TypeGate_OpenGenerics_OnlyTheGamesOwnComponents()
        {
            // A battle save names StaticGroup<> as a stored value. Nothing can be made from an open type.
            Type group = typeof(Artitas.World).Assembly.GetType("Artitas.Components.StaticGroup`1");
            Assert.NotNull(group);
            Assert.True(TypeGate.OpenGameType(group));
            foreach (Type t in new[] { typeof(List<>), typeof(Dictionary<,>), typeof(Action<>), typeof(string), typeof(Artitas.World),
                typeof(System.Diagnostics.Process) })
            {
                Assert.False(TypeGate.OpenGameType(t), t.FullName);
            }
        }

        // ---- save and component contents ----------------------------------------------------

        private static SaveGate Gate()
        {
            SaveGate.Parse = s => { fsData d; string err; try { return WireReparse.TryParse(s, out d, out err) ? d : null; } catch { return null; } };
            return new SaveGate(n => n == "Good.Type", k => k == "3", c => c.StartsWith("Good."),
                v => !v.StartsWith("System."), m => m == "Good.Missions");
        }

        private static string Payload(string json)
        {
            SaveGate g = Gate();
            return g.CheckTree(SaveGate.Parse(json));
        }

        [Fact]
        public void ComponentPayload_HostileContentsAreRefused()
        {
            Assert.Null(Payload("{\"a\":1,\"b\":[{\"$type\":\"Good.Type\",\"x\":\"plain text.\"}],\"p\":\"ST-::-item/x.json\",\"t\":{\"$t\":\"3\"}}"));
            Assert.Null(Payload("{\"MethodType\":\"Good.Missions\",\"Method\":\"Done\"}"));
            Assert.Null(Payload("\"//8AAAAA/base64==\""));
            foreach (string bad in new[]
            {
                "{\"$type\":\"System.Diagnostics.Process\"}", "{\"a\":[[{\"$type\":\"System.IO.FileInfo\"}]]}", "{\"$type\":{\"x\":1}}",
                "{\"$type\":5}", "{\"$t\":\"16\"}", "{\"$t\":null}", "{\"$content\":\"System.IO.File\",\"$t\":\"3\"}",
                "{\"MethodType\":\"System.IO.File\",\"Method\":\"Delete\"}", "{\"MethodType\":{\"$content\":\"Good.Missions\"}}",
                "{\"path\":\"C:\\\\x\\\\y.png\"}", "{\"a\":\"..\\\\..\\\\y.png\"}", "\"\\\\\\\\server\\\\share\\\\a\"", "\"file:///c:/x\"",
                "{\"assetPath\":\"/etc/x\"}", "\"ST-::-/etc/x\"", "\"ST-::-C:/x.json\"", "\"ST-::-a/../../x.json\"",
            })
            {
                Assert.NotNull(Payload(bad));
            }
        }

        /// <summary>Writes the binary entries the game's save uses.</summary>
        private sealed class World
        {
            internal readonly MemoryStream S = new MemoryStream();
            private readonly BinaryWriter _w;
            private bool _typed;
            internal World() { _w = new BinaryWriter(S); }
            private void Str(string s, bool wide)
            {
                _w.Write((byte)(wide ? 1 : 0));
                _w.Write(s.Length);
                _w.Write(wide ? Encoding.Unicode.GetBytes(s) : s.Select(c => (byte)c).ToArray());
            }
            internal World Open(string name, string type = null)
            {
                _w.Write((byte)(name != null ? 3 : 4));
                if (name != null) { Str(name, false); }
                if (_typed && type == null) { _w.Write((byte)48); _w.Write(0); return this; }
                _w.Write((byte)47);
                _w.Write(type == null ? 0 : 1);
                Str(type ?? "System.Collections.Generic.Dictionary`2[[System.String, mscorlib],[FullSerializer.fsData, x]], mscorlib", false);
                _typed |= type == null;
                return this;
            }
            internal World Close() { _w.Write((byte)5); return this; }
            internal World Text(string name, string value, bool wide = false) { _w.Write((byte)39); Str(name, false); Str(value, wide); return this; }
            internal World Num(string name, long v) { _w.Write((byte)27); Str(name, false); _w.Write(v); return this; }
            internal World Raw(params byte[] b) { _w.Write(b); return this; }
        }

        private static byte[] SaveOf(byte[] world)
        {
            var z = new MemoryStream();
            using (var g = new GZipStream(z, CompressionMode.Compress, true)) { g.Write(world, 0, world.Length); }
            return Encoding.UTF8.GetBytes("{\"asset\":{\"name\":\"x\",\"worldData\":\"" + Convert.ToBase64String(z.ToArray()) + "\"}}");
        }

        private static string Check(World w) { return Gate().Check(SaveOf(w.S.ToArray())); }

        /// <summary>Refused by the rule meant for it, not because the file could not be read at all.</summary>
        private static void Refused(string why, string part)
        {
            Assert.True(why != null && why.Contains(part), "wanted '" + part + "', got '" + why + "'");
        }

        private static World Good()
        {
            return new World().Open(null).Open("ComponentIDs").Num("Good.Name", 1).Close()
                .Open("e").Text("$type", "Good.Type").Text("$t", "3").Text("t", "h\u00e9llo", true).Num("n", 5).Close().Close();
        }

        [Fact]
        public void Save_GoodOneIsAccepted_HostileOnesAreNot()
        {
            Assert.Null(Check(Good()));
            Refused(Check(new World().Open(null).Text("$type", "System.Diagnostics.Process").Close()), "type System");
            Refused(Check(new World().Open(null).Text("$type", "System.IO.FileInfo", true).Close()), "type System");
            Refused(Check(new World().Open(null).Text("$t", "16").Close()), "type key");
            Refused(Check(new World().Open(null).Text("MethodType", "System.IO.File").Close()), "stored method");
            Refused(Check(new World().Open(null).Open("$type").Close().Close()), "not text");
            Refused(Check(new World().Open(null).Text("p", "D:\\secret.png").Close()), "path outside");
            Refused(Check(new World().Open(null).Open("ComponentIDs").Num("System.String", 1).Close().Close()), "component");
            Refused(Check(new World().Open(null, "System.Diagnostics.Process, System").Close()), "node type");
            Refused(Check(new World().Raw(9, 0, 1, 0, 0, 0, 65)), "unexpected entry"); // the game never writes it
            Refused(Check(new World().Open(null)), "cut short");
            Refused(Check(new World().Raw(5)), "unbalanced");
            Refused(Check(new World().Raw(40, 0, 0xFF, 0xFF, 0xFF, 0x7F)), "InvalidData"); // a 2 GB string
            Refused(Check(new World().Raw(40, 0, 0xFF, 0xFF, 0xFF, 0xFF)), "InvalidData"); // a negative length
        }

        [Fact]
        public void Save_DeepAndHugeWorldsAreRefused()
        {
            var deep = new World();
            for (int i = 0; i < 5000; i++) { deep.Open(i == 0 ? null : "a"); }
            Refused(Check(deep), "nested");
            var bomb = new byte[SaveGate.MaxWorldBytes + 1000]; // packs to about 130 KB
            for (int i = 0; i < bomb.Length; i++) { bomb[i] = 46; }
            Refused(Gate().Check(SaveOf(bomb)), "too large");
        }

        [Fact]
        public void Save_DamagedAtRandom_NeverThrows()
        {
            var rnd = new Random(99);
            int ok = 0, ruled = 0;
            byte[] world = Good().S.ToArray();
            for (int i = 0; i < 4000; i++)
            {
                byte[] w = (byte[])world.Clone();
                for (int e = 0; e <= rnd.Next(4); e++) { w[rnd.Next(w.Length)] = (byte)rnd.Next(256); }
                string why = Gate().Check(SaveOf(rnd.Next(3) == 0 ? w.Take(rnd.Next(w.Length)).ToArray() : w));
                if (why == null) { ok++; } else if (!why.StartsWith("unreadable")) { ruled++; }
            }
            Assert.True(ok > 100 && ruled > 100, "accepted " + ok + ", refused by a rule " + ruled); // the damage reached the checks
            byte[] file = SaveOf(world);
            for (int i = 0; i < 2000; i++)
            {
                byte[] f = (byte[])file.Clone();
                f[rnd.Next(f.Length)] = (byte)rnd.Next(256);
                Gate().Check(rnd.Next(3) == 0 ? f.Take(rnd.Next(f.Length)).ToArray() : f);
            }
            Assert.NotNull(Gate().Check(null));
            Assert.NotNull(Gate().Check(new byte[0]));
        }

        // ---- memory held for the host --------------------------------------------------------

        [Fact]
        public void PositionsWaitingToApply_AreBounded()
        {
            var pos = new PosCoalescer();
            var payload = new byte[256 * 1024];
            for (int i = 0; i < 2000; i++)
            {
                pos.Offer(new PosDeltaMsg { Seq = i + 1, Ops = new[] { new DeltaOp { EntityId = i, ComponentType = "x", Payload = payload } } });
            }
            Assert.True(pos.PendingCount * (long)payload.Length <= PosCoalescer.MaxBytes);
            pos.Drain();
            pos.Offer(new PosDeltaMsg { Seq = 9999, Ops = new[] { new DeltaOp { EntityId = 1, ComponentType = "x", Payload = payload } } });
            Assert.Equal(1, pos.PendingCount);
        }

        [Fact]
        public void EntitiesAndTypeNamesFromTheWire_AreBounded()
        {
            int made = 0;
            var map = new EntityIdMap(id => true, () => 1000000 + made++);
            map.BaselineAllocated = 0;
            int gid;
            for (int i = 0; i < EntityIdMap.MaxPlaceholders + 5000; i++) { map.Resolve(i, true, out gid); }
            Assert.Equal(EntityIdMap.MaxPlaceholders, made);
            var types = new ComponentTypeResolver();
            for (int i = 0; i < 9000; i++) { Assert.Null(types.Resolve("No.Such" + i, null)); }
            Assert.True(types.UnresolvableCount <= 8192);
        }
    }
}
