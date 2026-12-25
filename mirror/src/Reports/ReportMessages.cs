// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using X2Coop.Net;

namespace X2Coop.Reports
{
    public enum ReportLevel : byte { Info = 1, Warn = 2, Error = 3 }

    /// <summary>Where a line comes from.</summary>
    public enum ReportSource : byte
    {
        Now = 1,     // this run of the guest's game
        Earlier = 2, // left unsent by a run that closed properly
        Crash = 3,   // end of the mod's log of a run that did not close properly
        GameLog = 4, // crash lines of the game's own log of that run
    }

    public struct ReportLine
    {
        public long Ticks;     // the guest's local clock, DateTime ticks; 0 when unknown
        public ReportLevel Level;
        public ReportSource Source;
        public int Repeat;     // how often this same line came up, at least 1
        public string Text;    // one line, names and addresses already taken out by the guest
    }

    /// <summary>
    /// G->H: what went wrong on the guest's side, so nobody has to send log files. One of these is
    /// under way at a time; the guest keeps it until the host has answered with a ReportReceipt.
    /// </summary>
    public sealed class ReportLinesMsg : NetMessage
    {
        public const int MaxLines = 24, MaxTextBytes = 1500, MaxRepeat = 1000000;

        public long Run;      // random per run of the guest's game: a repeated batch is written once
        public int Batch;
        public int LeftOut;   // lines the guest's own limits dropped since the batch before
        public ReportLine[] Lines = new ReportLine[0];

        public override MsgType Type => MsgType.ReportLines;
        internal override int SizeHint => 4096;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Lines == null || Lines.Length == 0 || Lines.Length > MaxLines || Batch < 1 || LeftOut < 0) { return false; }
            w.Put(Run);
            w.Put(Batch);
            w.Put(LeftOut);
            w.Put((byte)Lines.Length);
            foreach (ReportLine l in Lines)
            {
                if (!Valid(l)) { return false; }
                w.Put(l.Ticks);
                w.Put((byte)l.Level);
                w.Put((byte)l.Source);
                w.Put(l.Repeat);
                if (!w.PutString(l.Text, MaxTextBytes)) { return false; }
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Run = r.GetLong();
            Batch = r.GetInt();
            LeftOut = r.GetInt();
            int n = r.GetByte();
            if (r.Failed || Batch < 1 || LeftOut < 0 || n < 1 || n > MaxLines) { r.Fail(); return; }
            var lines = new ReportLine[n];
            for (int i = 0; i < n; i++)
            {
                lines[i].Ticks = r.GetLong();
                lines[i].Level = (ReportLevel)r.GetByte();
                lines[i].Source = (ReportSource)r.GetByte();
                lines[i].Repeat = r.GetInt();
                lines[i].Text = r.GetString(MaxTextBytes);
                if (r.Failed || !Valid(lines[i])) { r.Fail(); return; }
            }
            Lines = lines;
        }

        private static bool Valid(ReportLine l)
        {
            return l.Ticks >= 0 && l.Ticks <= DateTime.MaxValue.Ticks
                && l.Level >= ReportLevel.Info && l.Level <= ReportLevel.Error
                && l.Source >= ReportSource.Now && l.Source <= ReportSource.GameLog
                && l.Repeat >= 1 && l.Repeat <= MaxRepeat && !string.IsNullOrEmpty(l.Text);
        }
    }

    /// <summary>H->G: that batch is safe. Stop = no more this session, the host's file is full.</summary>
    public sealed class ReportReceiptMsg : NetMessage
    {
        public long Run;
        public int Batch;
        public bool Stop;

        public override MsgType Type => MsgType.ReportReceipt;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Run);
            w.Put(Batch);
            w.Put(Stop);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Run = r.GetLong();
            Batch = r.GetInt();
            byte b = r.GetByte();
            if (b > 1) { r.Fail(); }
            Stop = b == 1;
        }
    }
}
