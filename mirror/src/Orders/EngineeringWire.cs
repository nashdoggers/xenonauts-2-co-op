// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;

namespace X2Coop.Net
{
    internal static class EngineeringLimits
    {
        public const int Bases = 16;
        public const int Queue = 128;
        public const int Items = 512;
        public const int NameBytes = 256;
        public const int DetailBytes = 512;
        public const int Units = 20;        // most units one order may ask for
        public const int More = 1000;       // and when it raises one queue entry, as a typed number does
    }

    /// <summary>One project the guest may order. Cost is text for reading, never for deciding.</summary>
    public struct EngineeringItem
    {
        public int Key;
        public string Name;
        public string Cost;
        public int Id;                      // the host's entity, to find what the guest clicked
    }

    /// <summary>One entry of a base's queue.</summary>
    public struct EngineeringTask
    {
        public int Key;
        public string Name;
        public int Done;
        public int Total;
        public int Id;                      // the host's entity
    }

    public sealed class EngineeringBase
    {
        public int Key;
        public string Name = string.Empty;
        public long Revision;               // changes when this queue changes
        public int Capacity;
        public bool Staffed;                // false: no engineers, so nothing would get done
        public EngineeringTask[] Queue = new EngineeringTask[0];
        public byte[] Can = new byte[0];    // one per item: 1 = the game would accept it here now
        public int QueueId;                 // the host's entity of this queue
    }

    /// <summary>H->G: every base's workshop queue and what may be ordered. Keys only mean something within one epoch.</summary>
    public sealed class EngineeringViewMsg : NetMessage
    {
        public bool Allowed;                // false: the host switched guest orders off
        public Guid Epoch;
        public long LastSequence;
        public EngineeringItem[] Items = new EngineeringItem[0];
        public EngineeringBase[] Bases = new EngineeringBase[0];

        public override MsgType Type => MsgType.EngineeringView;
        internal override int SizeHint => 4096;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Items == null || Bases == null || Items.Length > EngineeringLimits.Items
                || Bases.Length > EngineeringLimits.Bases) { return false; }
            w.Put(Allowed);
            w.PutGuid(Epoch);
            w.Put(LastSequence);
            w.Put(Items.Length);
            foreach (EngineeringItem i in Items)
            {
                w.Put(i.Key);
                if (!w.PutString(i.Name, EngineeringLimits.NameBytes)
                    || !w.PutString(i.Cost, EngineeringLimits.NameBytes)) { return false; }
            }
            w.Put(Bases.Length);
            foreach (EngineeringBase b in Bases)
            {
                if (b == null || b.Queue == null || b.Can == null || b.Can.Length != Items.Length
                    || b.Queue.Length > EngineeringLimits.Queue) { return false; }
                w.Put(b.Key);
                if (!w.PutString(b.Name, EngineeringLimits.NameBytes)) { return false; }
                w.Put(b.Revision);
                w.Put(b.Capacity);
                w.Put(b.Staffed);
                w.Put(b.Queue.Length);
                foreach (EngineeringTask t in b.Queue)
                {
                    w.Put(t.Key);
                    if (!w.PutString(t.Name, EngineeringLimits.NameBytes)) { return false; }
                    w.Put(t.Done);
                    w.Put(t.Total);
                }
                w.Put(b.Can);
            }
            foreach (EngineeringItem i in Items) { w.Put(i.Id); }
            foreach (EngineeringBase b in Bases)
            {
                w.Put(b.QueueId);
                foreach (EngineeringTask t in b.Queue) { w.Put(t.Id); }
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Allowed = r.GetBool();
            Epoch = r.GetGuid();
            LastSequence = r.GetLong();
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > EngineeringLimits.Items) { r.Fail(); return; }
            Items = new EngineeringItem[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Items[i].Key = r.GetInt();
                Items[i].Name = r.GetString(EngineeringLimits.NameBytes);
                Items[i].Cost = r.GetString(EngineeringLimits.NameBytes);
            }
            int m = r.GetInt();
            if (r.Failed || m < 0 || m > EngineeringLimits.Bases) { r.Fail(); return; }
            Bases = new EngineeringBase[m];
            for (int i = 0; i < m; i++)
            {
                var b = Bases[i] = new EngineeringBase();
                b.Key = r.GetInt();
                b.Name = r.GetString(EngineeringLimits.NameBytes);
                b.Revision = r.GetLong();
                b.Capacity = r.GetInt();
                b.Staffed = r.GetBool();
                int q = r.GetInt();
                if (r.Failed || q < 0 || q > EngineeringLimits.Queue) { r.Fail(); return; }
                b.Queue = new EngineeringTask[q];
                for (int k = 0; k < q && !r.Failed; k++)
                {
                    b.Queue[k].Key = r.GetInt();
                    b.Queue[k].Name = r.GetString(EngineeringLimits.NameBytes);
                    b.Queue[k].Done = r.GetInt();
                    b.Queue[k].Total = r.GetInt();
                }
                b.Can = r.GetBytes(n);
            }
            for (int i = 0; i < n && !r.Failed; i++) { Items[i].Id = r.GetInt(); }
            for (int i = 0; i < m && !r.Failed; i++)
            {
                Bases[i].QueueId = r.GetInt();
                for (int k = 0; k < Bases[i].Queue.Length && !r.Failed; k++) { Bases[i].Queue[k].Id = r.GetInt(); }
            }
        }
    }

    /// <summary>What a guest may ask for. Cancelling is not here on purpose: only the host cancels.</summary>
    public enum EngineeringAction : byte
    {
        Add = 1,
        MoveUp = 2,
        More = 3,           // raise exactly this queue entry
        AddUnstaffed = 4,   // Add, although nobody works there: the guest answered the game's own question
    }

    /// <summary>G->H: one order against one base's queue.</summary>
    public sealed class EngineeringOrderMsg : NetMessage
    {
        public Guid Epoch;
        public long Sequence;
        public EngineeringAction Action;
        public int Base;
        public long Revision;               // that base's revision when the guest decided
        public int Target;                  // an item key for Add and AddUnstaffed, a queue entry's key for MoveUp and More
        public int Units;

        public override MsgType Type => MsgType.EngineeringOrder;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put((byte)Action);
            w.Put(Base);
            w.Put(Revision);
            w.Put(Target);
            w.Put(Units);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            Action = (EngineeringAction)r.GetByte();
            Base = r.GetInt();
            Revision = r.GetLong();
            Target = r.GetInt();
            Units = r.GetInt();
        }

        internal bool Same(EngineeringOrderMsg o)
        {
            return o != null && Epoch == o.Epoch && Sequence == o.Sequence && Action == o.Action && Base == o.Base
                && Revision == o.Revision && Target == o.Target && Units == o.Units;
        }
    }

    public enum EngineeringResult : byte
    {
        Applied = 1,
        QueueChanged = 2,   // the order was made against an older queue
        Refused = 3,        // the game's own check said no; Detail has its words
        NoEngineers = 4,
        Unknown = 5,        // base, project or queue entry no longer there
        NotReady = 6,       // nothing was looked at; the same sequence may be used again
        Reused = 7,         // this sequence was already used for another order
        OutOfOrder = 8,
        WrongEpoch = 9,
        Unsure = 10,        // the game failed half way; the host starts a new epoch
        BadOrder = 11,
    }

    /// <summary>H->G: the host's answer to one order.</summary>
    public sealed class EngineeringReceiptMsg : NetMessage
    {
        public Guid Epoch;
        public long Sequence;
        public EngineeringResult Result;
        public int Units;                   // how many were really queued
        public int Spent;                   // money taken by the host's game
        public string Detail = string.Empty;

        public override MsgType Type => MsgType.EngineeringReceipt;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put((byte)Result);
            w.Put(Units);
            w.Put(Spent);
            return w.PutString(Detail, EngineeringLimits.DetailBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            Result = (EngineeringResult)r.GetByte();
            Units = r.GetInt();
            Spent = r.GetInt();
            Detail = r.GetString(EngineeringLimits.DetailBytes);
        }
    }
}
