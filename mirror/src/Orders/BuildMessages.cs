using System;
using System.Linq;

namespace X2Coop.Net
{
    /// <summary>What a guest order asks the host to do.</summary>
    public enum BuildAction : byte
    {
        Construct = 1,
        HireStaff = 2,   // Target = staff kind (BuildLink.Scientist / Engineer), Quantity = how many
        HireSoldier = 3, // Target = one person in the soldier hiring pool, Also = more of them
    }

    /// <summary>The host's answer to one order.</summary>
    public enum BuildCode : byte
    {
        Applied = 1,
        Refused = 2,       // the game's own checks said no; Text has its reason
        NeedsConfirm = 3,  // the game would ask "are you sure?"; send again with Confirmed
        Stale = 4,         // the base changed since the guest's view
        BadSequence = 5,
        NotReady = 6,
        Unknown = 7,       // outcome not confirmed: new epoch, look at the base first
    }

    public struct BuildBase
    {
        public int Key;
        public string Name;
        public byte Width;
        public byte Depth;
        public byte[] Cells; // Width * Depth, row by row from the top: 0 free, 1 built, 2 being built
        public int Entity;   // the host's number of the base: how the guest finds the one on its screen
    }

    public struct BuildType
    {
        public int Key;
        public string Name;
        public long Cost;
        public int Hours;
        public byte Width;
        public byte Depth;
        public string Path; // the building's file inside the game's content, the same on both PCs
    }

    public struct BuildHire
    {
        public BuildAction Action;
        public int Key;
        public string Name;
        public long Cost;
        public int Entity; // the host's number of the soldier, -1 for staff
    }

    /// <summary>H->G: bases, buildable types and people for hire. Keys only mean something within one epoch.</summary>
    public sealed class BuildViewMsg : NetMessage
    {
        public Guid Epoch;
        public long Revision;
        public long LastSequence;
        public bool Allowed;
        public long Funds;
        public BuildBase[] Bases = new BuildBase[0];
        public BuildType[] Types = new BuildType[0];
        public BuildHire[] Hires = new BuildHire[0];

        internal const int MaxBases = 32, MaxTypes = 128, MaxHires = 64, MaxCells = 400, MaxName = 128;

        public override MsgType Type => MsgType.BuildView;
        internal override int SizeHint => 2048;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Bases == null || Types == null || Hires == null || Bases.Length > MaxBases
                || Types.Length > MaxTypes || Hires.Length > MaxHires) { return false; }
            w.PutGuid(Epoch);
            w.Put(Revision);
            w.Put(LastSequence);
            w.Put(Allowed);
            w.Put(Funds);
            w.Put((byte)Bases.Length);
            foreach (BuildBase b in Bases)
            {
                if (b.Cells == null || b.Cells.Length != b.Width * b.Depth || b.Cells.Length > MaxCells) { return false; }
                w.Put(b.Key);
                if (!w.PutString(b.Name ?? string.Empty, MaxName)) { return false; }
                w.Put(b.Width);
                w.Put(b.Depth);
                w.Put(b.Cells);
                w.Put(b.Entity);
            }
            w.Put((byte)Types.Length);
            foreach (BuildType t in Types)
            {
                w.Put(t.Key);
                if (!w.PutString(t.Name ?? string.Empty, MaxName)) { return false; }
                w.Put(t.Cost);
                w.Put(t.Hours);
                w.Put(t.Width);
                w.Put(t.Depth);
                if (!w.PutString(t.Path ?? string.Empty, MaxName)) { return false; }
            }
            w.Put((byte)Hires.Length);
            foreach (BuildHire h in Hires)
            {
                w.Put((byte)h.Action);
                w.Put(h.Key);
                if (!w.PutString(h.Name ?? string.Empty, MaxName)) { return false; }
                w.Put(h.Cost);
                w.Put(h.Entity);
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Revision = r.GetLong();
            LastSequence = r.GetLong();
            Allowed = r.GetBool();
            Funds = r.GetLong();
            int n = r.GetByte();
            if (n > MaxBases) { r.Fail(); return; }
            Bases = new BuildBase[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                var b = new BuildBase
                {
                    Key = r.GetInt(), Name = r.GetString(MaxName), Width = r.GetByte(), Depth = r.GetByte(),
                };
                if (b.Width * b.Depth > MaxCells) { r.Fail(); return; }
                b.Cells = r.GetBytes(b.Width * b.Depth);
                b.Entity = r.GetInt();
                Bases[i] = b;
            }
            n = r.GetByte();
            if (n > MaxTypes) { r.Fail(); return; }
            Types = new BuildType[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Types[i] = new BuildType
                {
                    Key = r.GetInt(), Name = r.GetString(MaxName), Cost = r.GetLong(), Hours = r.GetInt(),
                    Width = r.GetByte(), Depth = r.GetByte(), Path = r.GetString(MaxName),
                };
            }
            n = r.GetByte();
            if (n > MaxHires) { r.Fail(); return; }
            Hires = new BuildHire[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Hires[i] = new BuildHire
                {
                    Action = (BuildAction)r.GetByte(), Key = r.GetInt(), Name = r.GetString(MaxName), Cost = r.GetLong(),
                    Entity = r.GetInt(),
                };
            }
        }
    }

    /// <summary>G->H: where may this building go in this base?</summary>
    public sealed class BuildCellsReqMsg : NetMessage
    {
        public Guid Epoch;
        public int BaseKey;
        public int TypeKey;

        public override MsgType Type => MsgType.BuildCellsReq;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(BaseKey);
            w.Put(TypeKey);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            BaseKey = r.GetInt();
            TypeKey = r.GetInt();
        }
    }

    /// <summary>H->G: the game's own placement answer for every cell. Bit 1 = as listed, bit 2 = turned.</summary>
    public sealed class BuildCellsMsg : NetMessage
    {
        public Guid Epoch;
        public long Revision;
        public int BaseKey;
        public int TypeKey;
        public byte[] Cells = new byte[0];
        public string Reason = string.Empty; // the game's words when no cell is allowed

        public override MsgType Type => MsgType.BuildCells;
        internal override int SizeHint => 512;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Cells == null || Cells.Length > BuildViewMsg.MaxCells) { return false; }
            w.PutGuid(Epoch);
            w.Put(Revision);
            w.Put(BaseKey);
            w.Put(TypeKey);
            w.PutBytesWithLength(Cells);
            return w.PutString(Reason ?? string.Empty, BuildReceiptMsg.MaxText);
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Revision = r.GetLong();
            BaseKey = r.GetInt();
            TypeKey = r.GetInt();
            Cells = r.GetBytesWithLength(BuildViewMsg.MaxCells);
            Reason = r.GetString(BuildReceiptMsg.MaxText);
        }
    }

    /// <summary>G->H: one order. Only a request; the host decides.</summary>
    public sealed class BuildOrderMsg : NetMessage
    {
        public Guid Epoch;
        public long Sequence;
        public long Revision;
        public BuildAction Action;
        public int BaseKey;
        public int Target;
        public byte X;
        public byte Y;
        public bool Turned;
        public byte Quantity;
        public bool Confirmed;
        public int[] Also = new int[0]; // more soldiers of the same order: all of them or none, as in the game

        internal const int MaxAlso = BuildViewMsg.MaxHires - 1;

        public override MsgType Type => MsgType.BuildOrder;

        internal bool SameAs(BuildOrderMsg o)
        {
            return o != null && Epoch == o.Epoch && Sequence == o.Sequence && Revision == o.Revision
                && Action == o.Action && BaseKey == o.BaseKey && Target == o.Target && X == o.X && Y == o.Y
                && Turned == o.Turned && Quantity == o.Quantity && Confirmed == o.Confirmed && Also.SequenceEqual(o.Also);
        }

        internal override bool WriteBody(MsgWriter w)
        {
            if (Also == null || Also.Length > MaxAlso) { return false; }
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put(Revision);
            w.Put((byte)Action);
            w.Put(BaseKey);
            w.Put(Target);
            w.Put(X);
            w.Put(Y);
            w.Put(Turned);
            w.Put(Quantity);
            w.Put(Confirmed);
            w.Put((byte)Also.Length);
            foreach (int key in Also) { w.Put(key); }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            Revision = r.GetLong();
            Action = (BuildAction)r.GetByte();
            BaseKey = r.GetInt();
            Target = r.GetInt();
            X = r.GetByte();
            Y = r.GetByte();
            Turned = r.GetBool();
            Quantity = r.GetByte();
            Confirmed = r.GetBool();
            int n = r.GetByte();
            if (n > MaxAlso) { r.Fail(); return; }
            Also = new int[n];
            for (int i = 0; i < n && !r.Failed; i++) { Also[i] = r.GetInt(); }
        }
    }

    /// <summary>H->G: the answer to one order.</summary>
    public sealed class BuildReceiptMsg : NetMessage
    {
        public Guid Epoch;
        public long Sequence;
        public BuildCode Code;
        public string Text = string.Empty;

        internal const int MaxText = 512;

        public override MsgType Type => MsgType.BuildReceipt;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put((byte)Code);
            return w.PutString(Text ?? string.Empty, MaxText);
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            Code = (BuildCode)r.GetByte();
            Text = r.GetString(MaxText);
        }
    }
}
