namespace X2Coop.Net
{
    /// <summary>What the host's air combat is doing. None also means "back on the map".</summary>
    public enum AirCombatPhase : byte
    {
        None = 0,
        Deploying = 1,   // the host is choosing a formation
        Fighting = 2,
        AutoResolve = 3,
        Result = 4,      // the host has the result dialog open
    }

    /// <summary>Outcome byte: the game's AirCombatOutcome.Condition + 1, 0 = not known yet.</summary>
    public enum AirCombatEnd : byte { Unknown = 0, UfoVictory = 1, UfoEscaped = 2, UfoDestroyed = 3 }

    /// <summary>One aircraft in the roster. Id is only valid for this combat.</summary>
    public struct AirUnitInfo
    {
        public int Id;
        public bool Alien;
        public ushort HitPoints;   // maximum
        public string Name;
    }

    /// <summary>H->G, reliable, sent when anything in it changes. Carries no orders.</summary>
    public sealed class AirCombatStatusMsg : NetMessage
    {
        public const int MaxUnits = 32;
        public const int MaxNameBytes = 96;

        public AirCombatPhase Phase;
        public AirCombatEnd End;
        public bool Live;          // frames follow
        public AirUnitInfo[] Units = new AirUnitInfo[0];

        public override MsgType Type => MsgType.AirCombatStatus;

        /// <summary>Banner text for the guest, null when the host is not in air combat.</summary>
        public string Text
        {
            get
            {
                switch (Phase)
                {
                    case AirCombatPhase.Deploying: return "Host is preparing an air combat";
                    case AirCombatPhase.Fighting: return "Host is in air combat";
                    case AirCombatPhase.AutoResolve: return "Host is auto-resolving an air combat";
                    case AirCombatPhase.Result:
                        return End == AirCombatEnd.UfoDestroyed ? "Air combat over: UFO destroyed"
                            : End == AirCombatEnd.UfoEscaped ? "Air combat over: UFO escaped"
                            : End == AirCombatEnd.UfoVictory ? "Air combat over: interceptors lost"
                            : "Air combat over";
                    default: return null;
                }
            }
        }

        internal override bool WriteBody(MsgWriter w)
        {
            if ((byte)Phase > 4 || (byte)End > 3 || Units == null || Units.Length > MaxUnits) { return false; }
            w.Put((byte)Phase);
            w.Put((byte)End);
            w.Put(Live);
            w.Put((byte)Units.Length);
            foreach (AirUnitInfo u in Units)
            {
                w.Put(u.Id);
                w.Put(u.Alien);
                w.Put(u.HitPoints);
                if (!w.PutString(u.Name ?? string.Empty, MaxNameBytes)) { return false; }
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            byte phase = r.GetByte(), end = r.GetByte();
            Live = r.GetBool();
            int n = r.GetByte();
            if (r.Failed || phase > 4 || end > 3 || n > MaxUnits) { r.Fail(); return; }
            Phase = (AirCombatPhase)phase;
            End = (AirCombatEnd)end;
            Units = new AirUnitInfo[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Units[i].Id = r.GetInt();
                Units[i].Alien = r.GetBool();
                Units[i].HitPoints = r.GetUShort();
                Units[i].Name = r.GetString(MaxNameBytes);
            }
        }
    }

    public enum AirUnitState : byte { Flying = 0, Destroyed = 1, Retreated = 2 }

    /// <summary>One moving thing. X and Z are map units x 8, Heading is 0-255 clockwise from north.</summary>
    public struct AirUnitFrame
    {
        public int Id;
        public short X, Z;
        public byte Heading;
        public ushort HitPoints;
        public AirUnitState State;
    }

    public struct AirShotFrame
    {
        public short X, Z;
        public bool Alien;
    }

    /// <summary>H->G picture of the fight, about ten a second. A newer one replaces a lost one.</summary>
    public sealed class AirCombatFrameMsg : NetMessage
    {
        public const int MaxShots = 80;
        public const float Scale = 8f;

        public int Number;
        public byte Speed;         // the host's combat speed, 0 = paused
        public AirUnitFrame[] Units = new AirUnitFrame[0];
        public AirShotFrame[] Shots = new AirShotFrame[0];

        public override MsgType Type => MsgType.AirCombatFrame;
        internal override int SizeHint => 512;

        public static short Pack(float v)
        {
            v *= Scale;
            return v != v ? (short)0 : v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : (short)v;
        }

        internal override bool WriteBody(MsgWriter w)
        {
            if (Units == null || Shots == null || Units.Length > AirCombatStatusMsg.MaxUnits || Shots.Length > MaxShots) { return false; }
            w.Put(Number);
            w.Put(Speed);
            w.Put((byte)Units.Length);
            foreach (AirUnitFrame u in Units)
            {
                w.Put(u.Id);
                w.Put((ushort)u.X);
                w.Put((ushort)u.Z);
                w.Put(u.Heading);
                w.Put(u.HitPoints);
                w.Put((byte)u.State);
            }
            w.Put((byte)Shots.Length);
            foreach (AirShotFrame s in Shots)
            {
                w.Put((ushort)s.X);
                w.Put((ushort)s.Z);
                w.Put(s.Alien);
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Number = r.GetInt();
            Speed = r.GetByte();
            int n = r.GetByte();
            if (r.Failed || n > AirCombatStatusMsg.MaxUnits) { r.Fail(); return; }
            Units = new AirUnitFrame[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Units[i].Id = r.GetInt();
                Units[i].X = (short)r.GetUShort();
                Units[i].Z = (short)r.GetUShort();
                Units[i].Heading = r.GetByte();
                Units[i].HitPoints = r.GetUShort();
                byte state = r.GetByte();
                if (state > 2) { r.Fail(); return; }
                Units[i].State = (AirUnitState)state;
            }
            n = r.GetByte();
            if (r.Failed || n > MaxShots) { r.Fail(); return; }
            Shots = new AirShotFrame[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Shots[i].X = (short)r.GetUShort();
                Shots[i].Z = (short)r.GetUShort();
                Shots[i].Alien = r.GetBool();
            }
        }
    }
}
