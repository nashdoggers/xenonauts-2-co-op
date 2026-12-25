// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;

namespace X2Coop.Net
{
    public enum AircraftKind : byte { Aircraft = 1, Squadron = 2, Ufo = 3, Site = 4 }

    public enum AircraftAction : byte { Launch = 1, Redirect = 2, Return = 3, Patrol = 4 }

    public enum AircraftAnswer : byte
    {
        Applied = 1,
        AskedHost = 2,    // the game shows the host a warning to confirm first
        Refused = 3,      // the game's own check said no; Text has its reason
        Changed = 4,      // the order was given against an older list
        BadSequence = 5,
        Busy = 6,         // the host has a window open, or is loading
        Closed = 7,       // the host does not allow aircraft orders
        Failed = 8,       // the game accepted the order but did not carry it out
    }

    /// <summary>One line of the guest's list. Key only means something within one epoch.</summary>
    public struct AircraftItem
    {
        public int Key;
        public AircraftKind Kind;
        public bool CanOrder;
        public string Name;
        public string Status;
        public int Id; // the host's entity: the guest finds the line of what was clicked on its own map by it
    }

    /// <summary>H->G: aircraft, squadrons in the air and targets the guest may choose from.</summary>
    public sealed class AircraftViewMsg : NetMessage
    {
        public const int MaxItems = 256;
        public const int MaxTextBytes = 256;

        public Guid Epoch;
        public bool Open;
        public long Revision;
        public long LastSequence;
        public AircraftItem[] Items = new AircraftItem[0];

        public override MsgType Type => MsgType.AircraftView;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Items == null || Items.Length > MaxItems) { return false; }
            w.PutGuid(Epoch);
            w.Put(Open);
            w.Put(Revision);
            w.Put(LastSequence);
            w.Put(Items.Length);
            foreach (AircraftItem i in Items)
            {
                w.Put(i.Key);
                w.Put((byte)i.Kind);
                w.Put(i.CanOrder);
                if (!w.PutString(i.Name ?? string.Empty, MaxTextBytes)
                    || !w.PutString(i.Status ?? string.Empty, MaxTextBytes) || i.Id < 0) { return false; }
                w.Put(i.Id);
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Open = r.GetBool();
            Revision = r.GetLong();
            LastSequence = r.GetLong();
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > MaxItems) { r.Fail(); return; }
            Items = new AircraftItem[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Items[i].Key = r.GetInt();
                byte kind = r.GetByte();
                if (kind < (byte)AircraftKind.Aircraft || kind > (byte)AircraftKind.Site) { r.Fail(); return; }
                Items[i].Kind = (AircraftKind)kind;
                Items[i].CanOrder = r.GetBool();
                Items[i].Name = r.GetString(MaxTextBytes);
                Items[i].Status = r.GetString(MaxTextBytes);
                Items[i].Id = r.GetInt();
                if (Items[i].Id < 0) { r.Fail(); return; }
            }
        }
    }

    /// <summary>G->H: one order. Target 0 means the map point X,Y, in thousandths of a map unit.</summary>
    public sealed class AircraftOrderMsg : NetMessage
    {
        public const int MaxUnits = 8; // the game's own limit is smaller, and is checked on the host

        public Guid Epoch;
        public long Sequence;
        public long Revision;
        public AircraftAction Action;
        public int[] Units = new int[0]; // aircraft keys for Launch, one squadron key otherwise
        public int Target;
        public int X;
        public int Y;

        public override MsgType Type => MsgType.AircraftOrder;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Units == null || Units.Length < 1 || Units.Length > MaxUnits
                || Action < AircraftAction.Launch || Action > AircraftAction.Patrol) { return false; }
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put(Revision);
            w.Put((byte)Action);
            w.Put((byte)Units.Length);
            foreach (int u in Units) { w.Put(u); }
            w.Put(Target);
            w.Put(X);
            w.Put(Y);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            Revision = r.GetLong();
            byte action = r.GetByte();
            int n = r.GetByte();
            if (r.Failed || action < (byte)AircraftAction.Launch || action > (byte)AircraftAction.Patrol
                || n < 1 || n > MaxUnits) { r.Fail(); return; }
            Action = (AircraftAction)action;
            Units = new int[n];
            for (int i = 0; i < n; i++) { Units[i] = r.GetInt(); }
            Target = r.GetInt();
            X = r.GetInt();
            Y = r.GetInt();
        }
    }

    /// <summary>H->G: the answer to one order. LastSequence is the highest number used up so far.</summary>
    public sealed class AircraftReceiptMsg : NetMessage
    {
        public Guid Epoch;
        public long Sequence;
        public long LastSequence;
        public AircraftAnswer Answer;
        public string Text = string.Empty;

        public override MsgType Type => MsgType.AircraftReceipt;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put(LastSequence);
            w.Put((byte)Answer);
            return w.PutString(Text ?? string.Empty, AircraftViewMsg.MaxTextBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            LastSequence = r.GetLong();
            byte a = r.GetByte();
            if (a < (byte)AircraftAnswer.Applied || a > (byte)AircraftAnswer.Failed) { r.Fail(); return; }
            Answer = (AircraftAnswer)a;
            Text = r.GetString(AircraftViewMsg.MaxTextBytes);
        }
    }
}
