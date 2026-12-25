// Chungus integration: Nash Doggers. Not part of the upstream mod.
namespace X2Coop.Net
{
    public enum BattleCueKind : byte
    {
        Animate = 1,   // Entity plays Trigger
        Walk = 2,      // Entity starts to walk
        Stand = 3,     // Entity stops walking
        Shot = 4,      // Entity (weapon) held by Other fires Third (ammunition) from From to To
        Hidden = 5,    // On = something the player may see begins, off = it is over
    }

    /// <summary>One thing to show. It never changes the battle: that is what the deltas are for.</summary>
    public struct BattleCue
    {
        public BattleCueKind Kind;
        public int Entity, Other, Third, Trigger;
        public byte Flags;
        public int Speed;                      // thousandths
        public int FromX, FromY, FromZ, ToX, ToY, ToZ; // thousandths
    }

    /// <summary>H->G: movements, shots and sounds of the battle the guest is watching (Battle/BattleCues.cs).</summary>
    public sealed class BattleCuesMsg : NetMessage
    {
        internal const int MaxCues = 128;

        public BattleCue[] Cues = new BattleCue[0];

        public override MsgType Type => MsgType.BattleCues;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Cues == null || Cues.Length > MaxCues) { return false; }
            w.Put(Cues.Length);
            foreach (BattleCue c in Cues)
            {
                w.Put((byte)c.Kind);
                w.Put(c.Entity);
                w.Put(c.Flags);
                if (c.Kind == BattleCueKind.Animate) { w.Put(c.Trigger); w.Put(c.Speed); }
                if (c.Kind != BattleCueKind.Shot) { continue; }
                w.Put(c.Other);
                w.Put(c.Third);
                w.Put(c.Speed);
                w.Put(c.FromX);
                w.Put(c.FromY);
                w.Put(c.FromZ);
                w.Put(c.ToX);
                w.Put(c.ToY);
                w.Put(c.ToZ);
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > MaxCues) { r.Fail(); return; }
            Cues = new BattleCue[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                var c = new BattleCue { Kind = (BattleCueKind)r.GetByte(), Entity = r.GetInt(), Flags = r.GetByte() };
                if (c.Kind < BattleCueKind.Animate || c.Kind > BattleCueKind.Hidden) { r.Fail(); return; }
                if (c.Kind == BattleCueKind.Animate) { c.Trigger = r.GetInt(); c.Speed = r.GetInt(); }
                if (c.Kind == BattleCueKind.Shot)
                {
                    c.Other = r.GetInt();
                    c.Third = r.GetInt();
                    c.Speed = r.GetInt();
                    c.FromX = r.GetInt();
                    c.FromY = r.GetInt();
                    c.FromZ = r.GetInt();
                    c.ToX = r.GetInt();
                    c.ToY = r.GetInt();
                    c.ToZ = r.GetInt();
                }
                Cues[i] = c;
            }
        }

        internal static BattleCuesMsg Sample(System.Guid id)
        {
            return new BattleCuesMsg
            {
                SessionId = id,
                Cues = new[]
                {
                    new BattleCue { Kind = BattleCueKind.Animate, Entity = 1044, Trigger = -558302, Flags = 3, Speed = -1000 },
                    new BattleCue { Kind = BattleCueKind.Walk, Entity = 1044 },
                    new BattleCue { Kind = BattleCueKind.Stand, Entity = 1044 },
                    new BattleCue { Kind = BattleCueKind.Shot, Entity = 1050, Other = 1044, Third = 1051, Flags = 1, Speed = 120,
                        FromX = 4500, FromY = 1200, FromZ = 2500, ToX = -100, ToY = 900, ToZ = 12500 },
                    new BattleCue { Kind = BattleCueKind.Hidden, Flags = 1 },
                },
            };
        }
    }
}
