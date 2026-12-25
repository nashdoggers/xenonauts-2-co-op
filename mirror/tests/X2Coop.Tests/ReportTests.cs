// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FlyingWormConsole3.LiteNetLib.Utils;
using Xunit;
using X2Coop.Net;
using X2Coop.Reports;

namespace X2Coop.Tests
{
    /// <summary>Problem reports: nothing personal leaves the guest's PC, every size is bounded, and the host only ever writes plain lines.</summary>
    public class ReportTests
    {
        private static readonly DateTime Noon = new DateTime(2026, 12, 23, 12, 0, 0);
        private static readonly Guid Sid = new Guid("76543210-ba98-fedc-0123-456789abcdef");

        private static ReportScrub Scrub()
        {
            return new ReportScrub(new[] { "Zoe Quill", "zoeq" }, new[] { "QUILL-TOWER" }, new[] { @"C:\Users\zoeq", @"D:\Private Files\Zoe" });
        }

        private static void Scrubbed(string raw, string expected)
        {
            Assert.Equal(expected, Scrub().Clean(raw));
        }

        /// <summary>Whatever else is left, none of these may be.</summary>
        private static void Gone(string raw, params string[] secrets)
        {
            string s = Scrub().Clean(raw);
            Assert.NotNull(s);
            foreach (string x in secrets) { Assert.True(s.IndexOf(x, StringComparison.OrdinalIgnoreCase) < 0, "\"" + x + "\" is still in: " + s); }
        }

        // ---- names and paths ---------------------------------------------------------

        [Fact]
        public void Path_LosesEverythingUpToTheUserFolder()
        {
            Scrubbed(@"wrote C:\Users\zoeq\Documents\My Games\a.json ok", @"wrote <user-folder>\Documents\My Games\a.json ok");
            Scrubbed("C:/Users/zoeq/AppData/x", "<user-folder>/AppData/x");
            Scrubbed(@"c:\users\ZOEQ\x", @"<user-folder>\x");
            Scrubbed(@"""C:\\Users\\zoeq\\x""", @"""<user-folder>\\x""");
            Scrubbed("file:///C:/Users/zoeq/x", "file:///<user-folder>/x");
            Scrubbed(@"D:\Private Files\Zoe\Mods\a.dll", @"<user-folder>\Mods\a.dll");
        }

        [Fact]
        public void Path_OfAnotherAccountGoesToo()
        {
            Scrubbed(@"C:\Users\Someone Else\x", @"<user-folder>\x");
            Scrubbed(@"C:\Users\zoeq.QUILL-TOWER.000\x", @"<user-folder>.QUILL-TOWER.000\x".Replace("QUILL-TOWER", "<pc>"));
            Scrubbed(@"C:\Users\SOMEON~1\AppData", @"<user-folder>\AppData");
            Scrubbed(@"C:\Documents and Settings\Bob\x", @"<user-folder>\x");
            Scrubbed(@"Z:\home\deck\x and /home/bob/y", "<user-folder>\\x and <user-folder>/y");
            Gone(@"\\OTHERBOX\Users\Bob Marsh\x", "OTHERBOX", "Bob", "Marsh");
            Gone(@"in Users\Bob Marsh\x", "Bob", "Marsh");
            Gone(@"E:\Backup\Users\Bob Marsh\x", "Bob", "Marsh");
        }

        [Fact]
        public void Path_WithSpacesIsTakenWhole()
        {
            Gone(@"Could not find a part of the path ""C:\Users\Zoe Mary Quill\Saves\a b.json"".", "Zoe", "Mary", "Quill");
            Gone(@"no access: C:\Users\Zoe Mary Quill", "Zoe", "Mary", "Quill");
            Gone(@"C:\Users\O'Brien, Pat (work)\x", "Brien", "Pat", "work");
            Gone("C:/Users/Zoe%20Mary%20Quill/x", "Zoe", "Mary", "Quill");
            Gone("PATH=C:\\Users\\Ann Lee;C:\\Users\\Bo Lim\\bin", "Ann", "Lee", "Bo", "Lim");
            Gone("C:\\Users\\J\u00fcrgen Gro\u00df\\x", "rgen", "Gro");
        }

        [Fact]
        public void UserAndPcName_GoWhereverTheyStand()
        {
            Scrubbed("signed in as zoeq.", "signed in as <user>.");
            Scrubbed("UserName: 'Zoe Quill', PC quill-tower", "UserName: '<user>', PC <pc>");
            Scrubbed("Zoe_Quill, ZoeQuill, Zoe%20Quill", "<user>, <user>, <user>");
            Scrubbed("Hello Zoe", "Hello <user>");             // one part of the name
            Gone("zoeq2 theZoeqFolder D:\\ZoeqStuff\\x", "zoeq");  // inside a longer word
            Gone(@"\\QUILL-TOWER\share", "QUILL");
        }

        [Fact]
        public void HiddenCharacters_CannotSplitAName()
        {
            Gone("zo\u200beq and z\0oeq and C:\\Us\u200ders\\Bob\\x", "zoeq", "Bob");
        }

        [Fact]
        public void AName_CutInHalfByTheLimitGoesToo()
        {
            for (int part = 1; part <= 9; part++)
            {
                string raw = new string('.', ReportScrub.MaxRaw - 3 - part) + "by Zoe Quill was here";
                foreach (string s in new[] { raw, raw.Substring(0, ReportScrub.MaxRaw) })
                {
                    Assert.True(Scrub().Clean(s).IndexOf("by", StringComparison.Ordinal) < 0, "cut after " + part);
                }
            }
        }

        [Fact]
        public void EverydayAccountNames_LeaveLongerWordsAlone()
        {
            var s = new ReportScrub(new[] { "User", "Game" }, new[] { "PC" }, new string[0]);
            Assert.Equal("GameScreens said <user> on <pc>", s.Clean("GameScreens said user on PC"));
        }

        [Fact]
        public void ThisPc_IsKnown()
        {
            ReportScrub s = ReportScrub.ForThisPc();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string raw in new[] { home + "\\x", home.Replace('\\', '/') + "/x", "by " + Environment.UserName, "on " + Environment.MachineName,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "a.txt") })
            {
                string t = s.Clean(raw);
                Assert.True(t.Contains("<"), "nothing was taken out");
                Assert.True(t.IndexOf(Environment.UserName, StringComparison.OrdinalIgnoreCase) < 0, "the user name is still there");
                Assert.True(t.IndexOf(Path.GetFileName(home), StringComparison.OrdinalIgnoreCase) < 0, "the user folder is still there");
                Assert.True(t.IndexOf(Environment.MachineName, StringComparison.OrdinalIgnoreCase) < 0, "the PC name is still there");
            }
        }

        // ---- addresses ---------------------------------------------------------------

        [Fact]
        public void V4_GoesWithItsPort()
        {
            Scrubbed("to 26.99.1.2:27960 failed", "to <address> failed");
            Scrubbed("(192.168.0.1), 10.0.0.1.", "(<address>), <address>.");
            Scrubbed("ip=127.0.0.1;x", "ip=<address>;x");
            Gone("v1.2.3.4.5 a26.1.2.3b", "1.2.3.4", "26.1.2.3");
        }

        [Fact]
        public void V6_GoesInEveryShape()
        {
            foreach (string a in new[] { "2001:0db8:85a3:0000:0000:8a2e:0370:7334", "2001:db8::1", "fe80::1%12", "fe80::1%eth0", "::1", "::ffff:26.1.2.3",
                "[2001:db8::1]:27960", "[fe80::1%12]:27960", "FE80::ABCD", "1:2:3:4:5:6:7:8", "00:1A:2B:3C:4D:5E", "2001:db8:1:2:3:4" })
            {
                Scrubbed("to " + a + " failed", "to <address> failed");
                Scrubbed("host:" + a, "host:<address>");
            }
        }

        [Fact]
        public void TimesVersionsAndCode_Stay()
        {
            foreach (string s in new[] { "2026-12-23 12:34:56.789 took 1:02:03", "game version 7.29.0 != 7.28.1", "mod version 0.1.0-chungus5",
                "Artitas.World::Process Entity::Add(x)", "packs differ: host-only=[x2coop@0.1.0-chungus5,balance@2.3] guest-only=[]",
                "hash 0a1b2c3d4e5f seq=1235 ops=3/4 ms=12.5" })
            {
                Scrubbed(s, s);
            }
        }

        [Fact]
        public void Email_Goes()
        {
            Scrubbed("mail zoe.q+x2@mail.example.co.uk now", "mail <e-mail> now");
            Scrubbed("<bob@example.com>,bob%40example.com", "<<e-mail>>,<e-mail>");
        }

        // ---- shape of a line -----------------------------------------------------------

        [Fact]
        public void Exception_BecomesOneLineWithoutOffsets()
        {
            Scrubbed("x: Bad: no\r\n  at A.B (System.Int32 c) [0x0001a] in <0123456789abcdef>:0 \r\n  at C.D () [0x00000] in <0123>:0 \n",
                "x: Bad: no | at A.B (System.Int32 c) | at C.D ()");
        }

        [Fact]
        public void HugeAndHostileText_StaysFastAndShort()
        {
            var t = System.Diagnostics.Stopwatch.StartNew();
            foreach (string part in new[] { "a", ":", "1.", "\\", "C:\\Users\\", "a@", "a.", "zoe", "::", "/home/", " ", "%20", "[0x0", "\ud83d\ude00" })
            {
                string s = Scrub().Clean(string.Concat(Enumerable.Repeat(part, 100000)));
                Assert.True(s == null || s.Length <= ReportScrub.MaxRaw * 8, part);
            }
            Assert.True(t.ElapsedMilliseconds < 15000, "took " + t.ElapsedMilliseconds);
            Assert.Equal(string.Empty, Scrub().Clean(null));
            Assert.Equal(string.Empty, Scrub().Clean("\r\n \0"));
        }

        [Fact]
        public void Cut_NeverSplitsACharacter()
        {
            for (int max = 3; max < 40; max++)
            {
                string s = ReportScrub.Cut(string.Concat(Enumerable.Repeat("\u00e9\U0001F6F8\u4e2d", 20)), max);
                Assert.True(Encoding.UTF8.GetByteCount(s) <= max, "at " + max);
                Assert.Equal(s, new UTF8Encoding(false, true).GetString(new UTF8Encoding(false, true).GetBytes(s)));
            }
            Assert.Equal("abc", ReportScrub.Cut("abc", 3));
        }

        // ---- the guest's outbox ----------------------------------------------------------

        private static ReportOutbox Box() { return new ReportOutbox(s => Scrub().Clean(s), 77L); }

        private static ReportLine[] Drain(ReportOutbox box, ref long now, int batches = 1000)
        {
            var all = new List<ReportLine>();
            for (int i = 0; i < batches; i++)
            {
                now += ReportOutbox.BatchEveryMs;
                box.Digest(now);
                ReportLinesMsg m = box.Next(now);
                if (m == null) { break; }
                m.SessionId = Sid;
                byte[] wire = MsgCodec.Encode(m);
                Assert.NotNull(wire);
                Assert.True(wire.Length <= ReportOutbox.MaxBatchBytes + 256, "a batch of " + wire.Length + " bytes");
                all.AddRange(m.Lines);
                Assert.NotNull(box.Answered(m.Run, m.Batch, false));
            }
            return all.ToArray();
        }

        [Fact]
        public void Outbox_TakesWarningsErrorsAndStateLinesOnly()
        {
            ReportOutbox box = Box();
            box.Note(ReportLevel.Info, "net rx peer=0 type=TimeState", Noon);
            box.Note(ReportLevel.Info, "save receiver: chunk off=1", Noon);
            box.Note(ReportLevel.Info, "dev setting x2coop.port=1", Noon);
            box.Note(ReportLevel.Info, "ui: says NotConnected \"Not connected.\"", Noon);
            box.Note(ReportLevel.Info, "session guest: join rejected: mod version a != b", Noon);
            box.Note(ReportLevel.Warn, "w", Noon);
            box.Note(ReportLevel.Error, "e", Noon);
            long now = 0;
            ReportLine[] got = Drain(box, ref now);
            Assert.Equal(4, got.Length);
            Assert.True(got.All(l => l.Source == ReportSource.Now && l.Repeat == 1 && l.Ticks == Noon.Ticks));
        }

        [Fact]
        public void Outbox_ScrubsBeforeItKeeps()
        {
            ReportOutbox box = Box();
            box.Note(ReportLevel.Error, @"in C:\Users\Zoe Quill\x from 26.1.2.3", Noon);
            box.Digest(1000);
            Assert.Equal(@"in <user-folder>\x from <address>", Assert.Single(box.Unsent(10)).Text);
            var broken = new ReportOutbox(s => null, 1L);
            broken.Note(ReportLevel.Error, "secret", Noon);
            broken.Digest(1000);
            Assert.False(Assert.Single(broken.Unsent(10)).Text.Contains("secret"));
        }

        [Fact]
        public void Outbox_JoinsRepeats()
        {
            ReportOutbox box = Box();
            long now = 5000;
            for (int i = 0; i < 1000; i++) { box.Note(ReportLevel.Warn, "same", Noon); }
            for (int i = 0; i < 10; i++) { box.Note(ReportLevel.Warn, i % 2 == 0 ? "same" : "other", Noon); }
            ReportLine[] got = Drain(box, ref now, 1);
            Assert.Equal(2, got.Length);
            Assert.Equal(1005, got[0].Repeat);
            Assert.Equal(5, got[1].Repeat);
            // Once sent, the same line waits a minute and comes back once, with its number.
            int lines = 0, times = 0;
            for (int second = 0; second < 180; second++)
            {
                for (int i = 0; i < 60; i++) { box.Note(ReportLevel.Warn, "same", Noon); }
                foreach (ReportLine l in Drain(box, ref now, 1)) { lines++; times += l.Repeat; }
            }
            Assert.True(lines >= 2 && lines <= 3, lines + " lines");
            Assert.True(times > 6000, times + " times");
        }

        [Fact]
        public void Outbox_FloodIsHeldToAFewLinesASecond()
        {
            ReportOutbox box = Box();
            long now = 0;
            int got = 0;
            for (int second = 0; second < 60; second++)
            {
                for (int i = 0; i < 2000; i++) { box.Note(i % 2 == 0 ? ReportLevel.Warn : ReportLevel.Error, "line " + second + "/" + i, Noon); }
                got += Drain(box, ref now, 1).Length;
            }
            Assert.True(got >= 100 && got <= 100 + 6 * 61, got + " lines in a minute");
        }

        [Fact]
        public void Outbox_SaysHowManyLinesItLeftOut()
        {
            ReportOutbox box = Box();
            for (int i = 0; i < 1000; i++) { box.Note(ReportLevel.Warn, "line " + i, Noon); }
            long now = 1000;
            box.Digest(now);
            ReportLinesMsg m = box.Next(now);
            Assert.Equal(ReportLinesMsg.MaxLines, m.Lines.Length);
            Assert.Equal(1000 - 60, m.LeftOut);
        }

        [Fact]
        public void Outbox_BufferIsBoundedAndKeepsErrorsLongest()
        {
            ReportOutbox box = Box();
            long now = 0;
            box.Note(ReportLevel.Error, "the first error", Noon);
            for (int hour = 0; hour < 100; hour++)
            {
                now += 100000;
                for (int i = 0; i < 50; i++) { box.Note(ReportLevel.Info, "ui: says " + hour + "/" + i, Noon.AddMinutes(hour)); }
                box.Digest(now);
            }
            List<ReportLine> kept = box.Unsent(int.MaxValue);
            Assert.Equal(ReportOutbox.MaxKept, kept.Count);
            Assert.Equal("the first error", kept[0].Text);
            Assert.True(kept.Any(l => l.Text == "ui: says 99/49"));
            for (int i = 0; i < 400; i++)
            {
                now += 1000;
                box.Note(ReportLevel.Error, new string('x', 5000) + i, Noon);
                box.Digest(now);
            }
            Assert.True(box.Unsent(int.MaxValue).Sum(l => l.Text.Length) <= ReportOutbox.MaxKeptChars);
        }

        [Fact]
        public void Outbox_SessionHasACap()
        {
            ReportOutbox box = Box();
            long now = 0, bytes = 0;
            for (int i = 0; i < 400; i++)
            {
                for (int k = 0; k < 6; k++) { box.Note(k < 2 ? ReportLevel.Error : ReportLevel.Warn, new string('y', 1400) + i + "/" + k, Noon); }
                bytes += Drain(box, ref now, 1).Sum(l => (long)l.Text.Length);
            }
            Assert.True(bytes > ReportOutbox.MaxSessionBytes / 2 && bytes < ReportOutbox.MaxSessionBytes + ReportOutbox.MaxBatchBytes, bytes + " bytes");
            box.NewSession();
            Assert.True(Drain(box, ref now, 1).Length > 0);
        }

        [Fact]
        public void Outbox_OneBatchAtATimeAndAgainAfterADrop()
        {
            ReportOutbox box = Box();
            box.Note(ReportLevel.Error, "first", Noon);
            box.Digest(1000);
            ReportLinesMsg a = box.Next(1000);
            box.Note(ReportLevel.Error, "second", Noon);
            box.Digest(5000);
            Assert.Null(box.Next(5000));                         // no answer yet
            Assert.Null(box.Answered(78L, a.Batch, false));      // another run
            Assert.Null(box.Answered(77L, a.Batch + 1, false));  // another batch
            box.NewSession();                                    // the link dropped and is back
            ReportLinesMsg again = box.Next(6000);
            Assert.Equal(a.Batch, again.Batch);
            Assert.Equal("first", again.Lines[0].Text);
            Assert.NotNull(box.Answered(77L, a.Batch, false));
            Assert.Null(box.Answered(77L, a.Batch, false));
            Assert.Equal("second", box.Next(7000).Lines[0].Text);
        }

        [Fact]
        public void Outbox_GivesUpOnAHostThatNeverAnswersOrIsFull()
        {
            ReportOutbox box = Box();
            box.Note(ReportLevel.Error, "x", Noon);
            box.Digest(0);
            int sent = 0;
            for (long now = 1000; now < 3600000; now += 1000) { if (box.Next(now) != null) { sent++; } }
            Assert.Equal(ReportOutbox.MaxTries, sent);
            Assert.Equal(1, box.Unsent(10).Count); // still there for the next join
            box.NewSession();
            ReportLinesMsg m = box.Next(4000000);
            box.Note(ReportLevel.Error, "y", Noon);
            box.Digest(4000000);
            Assert.NotNull(box.Answered(m.Run, m.Batch, true));
            Assert.Null(box.Next(5000000));
        }

        [Fact]
        public void Outbox_OffAndHostingKeepNothing()
        {
            ReportOutbox box = Box();
            box.AddOld(new List<ReportLine> { new ReportLine { Text = "old", Level = ReportLevel.Error, Source = ReportSource.Crash, Repeat = 1 } }, "file");
            box.Note(ReportLevel.Error, "x", Noon);
            box.Digest(0);
            Assert.Equal("file", Assert.Single(box.SetOn(false)));
            box.Note(ReportLevel.Error, "while off", Noon);
            box.Digest(1000);
            Assert.Null(box.Next(100000));
            Assert.Empty(box.SetOn(true));
            box.Digest(2000);
            Assert.Null(box.Next(200000)); // nothing from before comes back
            Assert.Empty(box.Unsent(10));
            box.SetHosting(true);
            box.Note(ReportLevel.Error, "while hosting", Noon);
            box.SetHosting(false);
            box.Digest(3000);
            Assert.Null(box.Next(300000));
        }

        [Fact]
        public void Outbox_SwitchedOffWhileCleaningKeepsNothing()
        {
            ReportOutbox box = null;
            box = new ReportOutbox(s => { box.SetOn(false); return s; }, 1L);
            box.Note(ReportLevel.Error, "x", Noon);
            box.Digest(0);
            box.SetOn(true);
            Assert.Empty(box.Unsent(10));
        }

        [Fact]
        public void Outbox_OldLinesGoFirstAndAreReleasedOnceTheyArrived()
        {
            ReportOutbox box = Box();
            var old = Enumerable.Range(0, 40).Select(i => new ReportLine { Text = "old " + i, Level = ReportLevel.Info, Source = ReportSource.Crash, Repeat = 1 }).ToList();
            box.Note(ReportLevel.Error, "new", Noon);
            box.Digest(0);
            box.AddOld(old, "file");
            ReportLinesMsg a = box.Next(1000);
            Assert.True(a.Lines.All(l => l.Text.StartsWith("old")));
            Assert.Empty(box.Answered(77L, a.Batch, false));
            ReportLinesMsg b = box.Next(2000);
            Assert.Equal("new", b.Lines[b.Lines.Length - 1].Text);
            Assert.Equal("file", Assert.Single(box.Answered(77L, b.Batch, false)));
        }

        // ---- earlier runs ------------------------------------------------------------------

        private static void InFolder(Action<string> test)
        {
            string dir = Path.Combine(Path.GetTempPath(), "x2coop-report-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { test(dir); }
            finally { Directory.Delete(dir, true); }
        }

        private static List<ReportRuns.Found> Collect(string dir, bool running = false, params string[] gameLogs)
        {
            return ReportRuns.Collect(dir, 1, (p, s) => running, (a, b) => gameLogs, Scrub().Clean);
        }

        private static string Stamp(int second) { return Noon.AddSeconds(second).ToString("yyyy-MM-dd HH:mm:ss.fff") + " [X2Coop] "; }

        [Fact]
        public void SwitchedOff_StaysOffForTheNextStart()
        {
            InFolder(dir =>
            {
                Assert.False(ReportRuns.IsOff(dir));
                Assert.True(ReportRuns.Remember(dir, false));
                Assert.True(ReportRuns.IsOff(dir));
                Assert.True(ReportRuns.Remember(dir, true));
                Assert.False(ReportRuns.IsOff(dir));
                Assert.False(ReportRuns.Remember(Path.Combine(dir, "missing"), false));
            });
        }

        [Fact]
        public void CrashedRun_SendsTheEndOfItsLogOnce()
        {
            InFolder(dir =>
            {
                var log = new StringBuilder();
                for (int i = 0; i < 5000; i++) { log.Append(Stamp(i)).Append("[INFO] line ").Append(i).Append("\r\n").Append(Stamp(i)).Append("[INFO] net rx peer=0 type=Ping\r\n"); }
                log.Append(Stamp(5001)).Append("[ERROR] boom: Bad: C:\\Users\\Zoe Quill\\x\r\n  at A.B () [0x00001] in <00>:0 \r\n  at C.D ()\r\n");
                File.WriteAllText(Path.Combine(dir, "x2coop-8.log"), log.ToString());
                string marker = ReportRuns.MarkerPath(dir, 8);
                ReportRuns.Open(marker, Noon, "x2coop-8.log");
                Assert.Empty(Collect(dir, true)); // that copy is still open
                Assert.True(File.Exists(marker));

                ReportRuns.Found f = Assert.Single(Collect(dir));
                Assert.Equal(marker, f.Marker);
                Assert.True(f.Lines.Count <= ReportRuns.MaxLogLines + 2, f.Lines.Count + " lines");
                Assert.Contains("did not close properly", f.Lines[0].Text);
                ReportLine last = f.Lines.Last(l => l.Source == ReportSource.Crash);
                Assert.Equal(@"boom: Bad: <user-folder>\x | at A.B () | at C.D ()", last.Text);
                Assert.Equal(ReportLevel.Error, last.Level);
                Assert.Equal(Noon.AddSeconds(5001).Ticks, last.Ticks);
                Assert.True(f.Lines.Any(l => l.Text == "line 4999"));
                Assert.False(f.Lines.Any(l => l.Text.Contains("net rx")));
                ReportRuns.Delete(marker);
                Assert.Empty(Collect(dir));
            });
        }

        [Fact]
        public void ClosedRun_LeavesOnlyWhatItCouldNotSend()
        {
            InFolder(dir =>
            {
                string marker = ReportRuns.MarkerPath(dir, 8);
                ReportRuns.Open(marker, Noon, "x2coop-8.log");
                ReportRuns.Close(marker, null);
                Assert.False(File.Exists(marker));
                ReportRuns.Close(marker, new List<ReportLine> { new ReportLine { Text = "no host found", Level = ReportLevel.Warn, Source = ReportSource.Now, Ticks = 5, Repeat = 3 } });
                ReportLine l = Assert.Single(Assert.Single(Collect(dir)).Lines);
                Assert.Equal("no host found", l.Text);
                Assert.Equal(3, l.Repeat);
                Assert.Equal(5L, l.Ticks);
                Assert.Equal(ReportSource.Earlier, l.Source);
            });
        }

        [Fact]
        public void EarlierRuns_AreFewAndDamagedFilesGo()
        {
            InFolder(dir =>
            {
                for (int i = 10; i < 20; i++)
                {
                    ReportRuns.Open(ReportRuns.MarkerPath(dir, i), Noon, "x2coop-" + i + ".log");
                    ReportRuns.Close(ReportRuns.MarkerPath(dir, i + 100), new List<ReportLine> { new ReportLine { Text = "t", Level = ReportLevel.Warn, Repeat = 1 } });
                }
                Assert.Equal(2 * ReportRuns.MaxRuns, Collect(dir).Count);
                Assert.Equal(2 * ReportRuns.MaxRuns, Directory.GetFiles(dir).Length);
                foreach (string f in Directory.GetFiles(dir)) { File.Delete(f); }

                File.WriteAllText(ReportRuns.MarkerPath(dir, 5), "closed=1\nrubbish\n1\t9\t1\tx\n\t\t\t\n-1\t2\t99999999999\tok");
                File.WriteAllText(Path.Combine(dir, "secret.txt"), "secret");
                File.WriteAllText(ReportRuns.MarkerPath(dir, 6), "started=99999999999999999999\nlog=..\\secret.txt\n");
                File.WriteAllText(ReportRuns.MarkerPath(dir, 7), string.Empty);
                List<ReportRuns.Found> found = Collect(dir);
                Assert.False(found.SelectMany(f => f.Lines).Any(l => l.Text.Contains("secret")));
                foreach (ReportRuns.Found f in found) { AllFitTheWire(f.Lines); }
                Assert.True(File.Exists(Path.Combine(dir, "secret.txt")));
            });
        }

        [Fact]
        public void SwitchedOff_OldFilesGoUnread()
        {
            InFolder(dir =>
            {
                ReportRuns.Open(ReportRuns.MarkerPath(dir, 8), Noon, "x2coop-8.log");
                Assert.Empty(ReportRuns.Collect(dir, 1, (p, s) => false, (a, b) => new string[0], s => null));
                Assert.Empty(Directory.GetFiles(dir));
            });
        }

        [Fact]
        public void GameLog_GivesOnlyTheStackOfTheLastCrash()
        {
            InFolder(dir =>
            {
                string player = Path.Combine(dir, "Player-prev.log");
                var s = new StringBuilder();
                for (int i = 0; i < 400; i++) { s.Append("NullReferenceException: ordinary ").Append(i).Append("\r\n  at Ordinary.Frame ()\r\n"); }
                s.Append("Crash!!!\r\nSymInit: Symbol-SearchPath: '.;C:\\Users\\Bob', symOptions: 534, UserName: 'zoeq'\r\nOS-Version: 10.0.0\r\n");
                for (int i = 0; i < 200; i++) { s.Append("C:\\Windows\\System32\\file").Append(i).Append(".dll:file.dll (00007FF8), size: 5\r\n"); }
                s.Append("========== OUTPUTTING STACK TRACE ==================\r\n");
                for (int i = 0; i < 90; i++) { s.Append("0x00007FFB12345678 (UnityPlayer) Frame").Append(i).Append("\r\n"); }
                File.WriteAllText(player, s.ToString());
                ReportRuns.Open(ReportRuns.MarkerPath(dir, 8), Noon, "x2coop-8.log");
                ReportLine[] got = Assert.Single(Collect(dir, false, player)).Lines.Where(l => l.Source == ReportSource.GameLog).ToArray();
                Assert.Equal(ReportRuns.MaxGameLines, got.Length);
                Assert.Equal("Crash!!!", got[0].Text);
                Assert.Equal("0x00007FFB12345678 (UnityPlayer) Frame0", got[1].Text);
                Assert.False(got.Any(l => l.Text.Contains("Ordinary") || l.Text.Contains("UserName") || l.Text.Contains(".dll")));
            });
        }

        private static void AllFitTheWire(List<ReportLine> lines)
        {
            for (int i = 0; i < lines.Count; i += ReportLinesMsg.MaxLines)
            {
                Assert.NotNull(MsgCodec.Encode(new ReportLinesMsg { SessionId = Sid, Run = 1, Batch = 1, Lines = lines.Skip(i).Take(ReportLinesMsg.MaxLines).ToArray() }));
            }
        }

        // ---- the wire ------------------------------------------------------------------------

        private static ReportLinesMsg Msg(int batch, params string[] texts)
        {
            return new ReportLinesMsg
            {
                SessionId = Sid, Run = 9, Batch = batch,
                Lines = texts.Select(t => new ReportLine { Ticks = Noon.Ticks, Level = ReportLevel.Warn, Source = ReportSource.Now, Repeat = 1, Text = t }).ToArray(),
            };
        }

        [Fact]
        public void Wire_RoundTrip()
        {
            ReportLinesMsg m = Msg(4, "caf\u00e9 \U0001F6F8", "b");
            m.LeftOut = 12;
            m.Lines[1] = new ReportLine { Ticks = 0, Level = ReportLevel.Error, Source = ReportSource.GameLog, Repeat = 999, Text = "z" };
            NetMessage back;
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(m), Sid, out back));
            var r = (ReportLinesMsg)back;
            Assert.Equal(9L, r.Run);
            Assert.Equal(4, r.Batch);
            Assert.Equal(12, r.LeftOut);
            for (int i = 0; i < 2; i++) { Assert.Equal(m.Lines[i], r.Lines[i]); }
            Assert.True(MsgCodec.TryDecode(MsgCodec.Encode(new ReportReceiptMsg { SessionId = Sid, Run = 9, Batch = 4, Stop = true }), Sid, out back));
            Assert.True(((ReportReceiptMsg)back).Stop);
            Assert.Equal(Protocol.ChannelReport, MsgCodec.ChannelFor(MsgType.ReportLines));
        }

        [Fact]
        public void Wire_RefusesWhatIsOutOfBounds()
        {
            Assert.True(Decodes(1, 0, 1, Noon.Ticks, 2, 1, 1, "ok"));
            Assert.False(Decodes(0, 0, 1, Noon.Ticks, 2, 1, 1, "batch"));
            Assert.False(Decodes(1, -1, 1, Noon.Ticks, 2, 1, 1, "left out"));
            Assert.False(Decodes(1, 0, 0, Noon.Ticks, 2, 1, 1, "no lines"));
            Assert.False(Decodes(1, 0, 255, Noon.Ticks, 2, 1, 1, "too many lines"));
            Assert.False(Decodes(1, 0, 2, Noon.Ticks, 2, 1, 1, "fewer than it says"));
            Assert.False(Decodes(1, 0, 1, -1, 2, 1, 1, "time"));
            Assert.False(Decodes(1, 0, 1, long.MaxValue, 2, 1, 1, "time"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 0, 1, 1, "level"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 4, 1, 1, "level"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 2, 0, 1, "source"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 2, 9, 1, "source"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 2, 1, 0, "repeat"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 2, 1, int.MaxValue, "repeat"));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 2, 1, 1, string.Empty));
            Assert.False(Decodes(1, 0, 1, Noon.Ticks, 2, 1, 1, new string('x', ReportLinesMsg.MaxTextBytes + 1)));
            Assert.Null(MsgCodec.Encode(Msg(1)));
            Assert.Null(MsgCodec.Encode(Msg(1, new string('x', ReportLinesMsg.MaxTextBytes + 1))));
            Assert.Null(MsgCodec.Encode(Msg(1, Enumerable.Repeat("x", ReportLinesMsg.MaxLines + 1).ToArray())));
        }

        private static bool Decodes(int batch, int leftOut, int count, long ticks, int level, int source, int repeat, string text)
        {
            var w = new NetDataWriter();
            w.Put((byte)MsgType.ReportLines);
            w.Put(Sid.ToByteArray());
            w.Put(9L);
            w.Put(batch);
            w.Put(leftOut);
            w.Put((byte)count);
            w.Put(ticks);
            w.Put((byte)level);
            w.Put((byte)source);
            w.Put(repeat);
            w.Put(text);
            NetMessage msg;
            return MsgCodec.TryDecode(w.CopyData(), Sid, out msg);
        }

        [Fact]
        public void Rules_OnlyTheAcceptedGuestInASession()
        {
            ReportLinesMsg m = Msg(1, "x");
            Assert.Null(MsgRules.Refuse(true, 3, 3, Sid, m));
            Assert.NotNull(MsgRules.Refuse(true, 3, 3, Guid.Empty, m)); // no session
            Assert.NotNull(MsgRules.Refuse(true, 4, 3, Sid, m));        // somebody else
            Assert.NotNull(MsgRules.Refuse(true, 3, -1, Sid, m));       // nobody accepted
            Assert.NotNull(MsgRules.Refuse(false, 3, 3, Sid, m));       // a host never sends them
        }

        // ---- the host's file --------------------------------------------------------------------

        [Fact]
        public void Host_WritesOnePlainLineEach()
        {
            InFolder(dir =>
            {
                var box = new ReportInbox(Path.Combine(dir, "f.log"));
                ReportLinesMsg m = Msg(1, "a\r\n2026-12-23 12:00:00.000 | - | ERROR | made up\u001b[31m\0\u202ered\t{0} %s", "b");
                m.Lines[1].Repeat = 5;
                m.Lines[1].Source = ReportSource.Crash;
                m.LeftOut = 3;
                Assert.Equal(ReportInbox.Verdict.Keep, box.Judge(Sid, m));
                box.Append(m, Noon.AddSeconds(1));
                string[] lines = File.ReadAllLines(box.FilePath);
                Assert.Equal(2 + 3, lines.Length); // two lines of heading
                Assert.Equal("2026-12-23 12:00:01.000 | - | NOTE | 3 more lines were left out by the limits", lines[2]);
                Assert.Equal("2026-12-23 12:00:01.000 | 2026-12-23 12:00:00.000 | WARN | a | 2026-12-23 12:00:00.000 | - | ERROR | made up[31mred {0} %s", lines[3]);
                Assert.Equal("2026-12-23 12:00:01.000 | 2026-12-23 12:00:00.000 | WARN (the game that crashed) | b  (5 times)", lines[4]);
            });
        }

        [Fact]
        public void Host_WritesARepeatedBatchOnce()
        {
            var box = new ReportInbox("unused");
            Assert.Equal(ReportInbox.Verdict.Keep, box.Judge(Sid, Msg(1, "a")));
            Assert.Equal(ReportInbox.Verdict.Known, box.Judge(Sid, Msg(1, "a")));
            Assert.Equal(ReportInbox.Verdict.Known, box.Judge(Guid.NewGuid(), Msg(1, "a"))); // after a rejoin too
            Assert.Equal(ReportInbox.Verdict.Keep, box.Judge(Sid, Msg(2, "b")));
            ReportLinesMsg other = Msg(1, "a");
            other.Run = 10; // the friend restarted the game
            Assert.Equal(ReportInbox.Verdict.Keep, box.Judge(Sid, other));
        }

        [Fact]
        public void Host_FileAndSessionAreBounded()
        {
            InFolder(dir =>
            {
                var box = new ReportInbox(Path.Combine(dir, "f.log"), 50000);
                string[] big = Enumerable.Repeat(new string('x', 1500), ReportLinesMsg.MaxLines).ToArray();
                ReportInbox.Verdict v = ReportInbox.Verdict.Keep;
                for (int i = 1; i < 10; i++)
                {
                    v = box.Judge(Sid, Msg(i, big));
                    if (v == ReportInbox.Verdict.Keep) { box.Append(Msg(i, big), Noon); }
                }
                Assert.Equal(ReportInbox.Verdict.Full, v);
                Assert.True(new FileInfo(box.FilePath).Length <= 50100);
                Assert.Contains("this file is full", File.ReadAllText(box.FilePath));

                var session = new ReportInbox("unused");
                int kept = 0;
                for (int i = 1; i < 1000; i++) { if (session.Judge(Sid, Msg(i, big)) == ReportInbox.Verdict.Keep) { kept++; } }
                Assert.True(kept * 1500L * ReportLinesMsg.MaxLines <= ReportInbox.MaxSessionBytes);
                Assert.Equal(ReportInbox.Verdict.Keep, session.Judge(Guid.NewGuid(), Msg(5000, "x")));
            });
        }

        [Fact]
        public void Host_AnUnwritableFileStopsQuietly()
        {
            Log.Clear();
            var box = new ReportInbox(Path.Combine(Path.GetTempPath(), "no-such-folder-" + Guid.NewGuid().ToString("N"), "f.log"));
            Assert.Equal(ReportInbox.Verdict.Keep, box.Judge(Sid, Msg(1, "a")));
            box.Append(Msg(1, "a"), Noon);
            Assert.Equal(ReportInbox.Verdict.Full, box.Judge(Sid, Msg(2, "a")));
            Assert.Empty(Log.Lines);
        }

        // ---- everything together --------------------------------------------------------------------

        [Fact]
        public void Worker_KeepsTheOrderAndSurvivesFailures()
        {
            var w = new ReportWorker();
            var seen = new List<int>();
            for (int i = 0; i < 50; i++)
            {
                int n = i;
                w.Post(() => { if (n % 10 == 0) { throw new Exception("x"); } seen.Add(n); });
            }
            w.Finish(5000);
            Assert.True(w.Idle);
            Assert.Equal(5, w.Faults);
            Assert.Equal(Enumerable.Range(0, 50).Where(n => n % 10 != 0).ToArray(), seen.ToArray());
        }

        [Fact]
        public void Feature_NeverLogsByItself()
        {
            Log.Clear();
            ReportOutbox box = Box();
            for (int i = 0; i < 2000; i++) { box.Note(ReportLevel.Error, i + new string('\u4e2d', 3000), Noon); }
            long now = 0;
            ReportLine[] got = Drain(box, ref now);
            Assert.True(got.Length > 0);
            Assert.True(got.All(l => Encoding.UTF8.GetByteCount(l.Text) <= ReportLinesMsg.MaxTextBytes));
            Assert.Empty(Log.Lines);
        }
    }
}
