using X2Coop.Battle;

namespace X2Coop.Net
{
    /// <summary>One weapon or thrown item a soldier can use.</summary>
    public struct BattleItem
    {
        public int Key;
        public int Id;              // the host's number for it, to find it in the guest's copy
        public string Name;
        public int Ammo, AmmoMax;   // -1 = uses none
        public string[] Modes;      // ids to send back in an order
        public int[] Costs;         // time units, same order as Modes
    }

    /// <summary>One soldier of the player side.</summary>
    public struct BattleSoldier
    {
        public int Key;
        public int Id;
        public string Name;
        public bool Yours, Able, Crouched;
        public int Floor, I, J, Facing;  // Facing: 0-7, 255 = unknown
        public int Time, TimeMax, Health, HealthMax;
        public BattleItem[] Items;
    }

    /// <summary>One enemy the player side can see now.</summary>
    public struct BattleTarget
    {
        public int Key;
        public int Id;
        public string Name;
        public int Floor, I, J;
    }

    /// <summary>H->G: who commands whom, what they can do, and what they can see. Keys mean nothing outside this battle.</summary>
    public sealed class BattleSquadMsg : NetMessage
    {
        internal const int MaxSoldiers = 48, MaxItems = 16, MaxModes = 16, MaxTargets = 128, MaxTextBytes = 256;

        public System.Guid Epoch;
        public int Round;
        public bool PlayersTurn, HostReady, GuestReady;
        public long LastSequence;
        public BattleSoldier[] Soldiers = new BattleSoldier[0];
        public BattleTarget[] Targets = new BattleTarget[0];

        public override MsgType Type => MsgType.BattleSquad;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Soldiers == null || Targets == null || Soldiers.Length > MaxSoldiers || Targets.Length > MaxTargets) { return false; }
            w.PutGuid(Epoch);
            w.Put(Round);
            w.Put(PlayersTurn);
            w.Put(HostReady);
            w.Put(GuestReady);
            w.Put(LastSequence);
            w.Put(Soldiers.Length);
            foreach (BattleSoldier s in Soldiers)
            {
                w.Put(s.Key);
                w.Put(s.Id);
                if (!w.PutString(s.Name ?? string.Empty, MaxTextBytes)) { return false; }
                w.Put(s.Yours);
                w.Put(s.Able);
                w.Put(s.Crouched);
                w.Put(s.Floor);
                w.Put(s.I);
                w.Put(s.J);
                w.Put((byte)s.Facing);
                w.Put(s.Time);
                w.Put(s.TimeMax);
                w.Put(s.Health);
                w.Put(s.HealthMax);
                BattleItem[] items = s.Items ?? new BattleItem[0];
                if (items.Length > MaxItems) { return false; }
                w.Put(items.Length);
                foreach (BattleItem it in items)
                {
                    string[] modes = it.Modes ?? new string[0];
                    if (modes.Length > MaxModes || (it.Costs == null ? 0 : it.Costs.Length) != modes.Length) { return false; }
                    w.Put(it.Key);
                    w.Put(it.Id);
                    if (!w.PutString(it.Name ?? string.Empty, MaxTextBytes)) { return false; }
                    w.Put(it.Ammo);
                    w.Put(it.AmmoMax);
                    w.Put(modes.Length);
                    for (int m = 0; m < modes.Length; m++)
                    {
                        if (!w.PutString(modes[m] ?? string.Empty, MaxTextBytes)) { return false; }
                        w.Put(it.Costs[m]);
                    }
                }
            }
            w.Put(Targets.Length);
            foreach (BattleTarget t in Targets)
            {
                w.Put(t.Key);
                w.Put(t.Id);
                if (!w.PutString(t.Name ?? string.Empty, MaxTextBytes)) { return false; }
                w.Put(t.Floor);
                w.Put(t.I);
                w.Put(t.J);
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Round = r.GetInt();
            PlayersTurn = r.GetBool();
            HostReady = r.GetBool();
            GuestReady = r.GetBool();
            LastSequence = r.GetLong();
            int n = Count(r, MaxSoldiers);
            Soldiers = new BattleSoldier[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                var s = new BattleSoldier
                {
                    Key = r.GetInt(), Id = r.GetInt(), Name = r.GetString(MaxTextBytes), Yours = r.GetBool(), Able = r.GetBool(), Crouched = r.GetBool(),
                    Floor = r.GetInt(), I = r.GetInt(), J = r.GetInt(), Facing = r.GetByte(),
                    Time = r.GetInt(), TimeMax = r.GetInt(), Health = r.GetInt(), HealthMax = r.GetInt(),
                };
                s.Items = new BattleItem[Count(r, MaxItems)];
                for (int k = 0; k < s.Items.Length && !r.Failed; k++)
                {
                    var it = new BattleItem { Key = r.GetInt(), Id = r.GetInt(), Name = r.GetString(MaxTextBytes), Ammo = r.GetInt(), AmmoMax = r.GetInt() };
                    int modes = Count(r, MaxModes);
                    it.Modes = new string[modes];
                    it.Costs = new int[modes];
                    for (int m = 0; m < modes && !r.Failed; m++)
                    {
                        it.Modes[m] = r.GetString(MaxTextBytes);
                        it.Costs[m] = r.GetInt();
                    }
                    s.Items[k] = it;
                }
                Soldiers[i] = s;
            }
            n = Count(r, MaxTargets);
            Targets = new BattleTarget[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Targets[i] = new BattleTarget
                {
                    Key = r.GetInt(), Id = r.GetInt(), Name = r.GetString(MaxTextBytes), Floor = r.GetInt(), I = r.GetInt(), J = r.GetInt(),
                };
            }
        }

        private static int Count(MsgReader r, int max)
        {
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > max) { r.Fail(); return 0; }
            return n;
        }
    }

    /// <summary>G->H: please do this with one of my soldiers.</summary>
    public sealed class BattleOrderMsg : NetMessage
    {
        public BattleOrder Order;

        public override MsgType Type => MsgType.BattleOrder;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Order.Epoch);
            w.Put(Order.Sequence);
            w.Put(Order.Round);
            w.Put((byte)Order.Action);
            w.Put(Order.Soldier);
            w.Put(Order.Target);
            w.Put(Order.Item);
            w.Put(Order.Thing);
            w.Put(Order.Floor);
            w.Put(Order.I);
            w.Put(Order.J);
            w.Put(Order.Force);
            return w.PutString(Order.Mode ?? string.Empty, BattleSquadMsg.MaxTextBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Order = new BattleOrder
            {
                Epoch = r.GetGuid(), Sequence = r.GetLong(), Round = r.GetInt(), Action = (BattleAction)r.GetByte(),
                Soldier = r.GetInt(), Target = r.GetInt(), Item = r.GetInt(), Thing = r.GetInt(),
                Floor = r.GetInt(), I = r.GetInt(), J = r.GetInt(), Force = r.GetBool(),
                Mode = r.GetString(BattleSquadMsg.MaxTextBytes),
            };
        }
    }

    /// <summary>H->G: what became of one order. Sent once, when it has finished or was refused.</summary>
    public sealed class BattleResultMsg : NetMessage
    {
        public System.Guid Epoch;
        public long Sequence;
        public BattleCode Code;
        public int Floor, I, J, Time, Ammo;  // of the soldier afterwards; -1 when refused before it was looked at
        public string Detail = string.Empty;

        public override MsgType Type => MsgType.BattleResult;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(Sequence);
            w.Put((byte)Code);
            w.Put(Floor);
            w.Put(I);
            w.Put(J);
            w.Put(Time);
            w.Put(Ammo);
            return w.PutString(Detail ?? string.Empty, BattleSquadMsg.MaxTextBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Sequence = r.GetLong();
            Code = (BattleCode)r.GetByte();
            Floor = r.GetInt();
            I = r.GetInt();
            J = r.GetInt();
            Time = r.GetInt();
            Ammo = r.GetInt();
            Detail = r.GetString(BattleSquadMsg.MaxTextBytes);
        }
    }

    /// <summary>G->H: I have finished this round, or I have changed my mind.</summary>
    public sealed class BattleReadyMsg : NetMessage
    {
        public System.Guid Epoch;
        public int Round;
        public bool Ready;

        public override MsgType Type => MsgType.BattleReady;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Epoch);
            w.Put(Round);
            w.Put(Ready);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Round = r.GetInt();
            Ready = r.GetBool();
        }
    }

    /// <summary>Samples for the codec self-test.</summary>
    internal static class BattleSample
    {
        internal static NetMessage Squad(System.Guid id)
        {
            var gun = new BattleItem { Key = 21, Id = 5021, Name = "Rifle", Ammo = 18, AmmoMax = 20, Modes = new[] { "single", "burst" }, Costs = new[] { 12, 24 } };
            return new BattleSquadMsg
            {
                SessionId = id, Epoch = id, Round = 3, PlayersTurn = true, GuestReady = true, LastSequence = 6L,
                Soldiers = new[]
                {
                    new BattleSoldier { Key = 4, Id = 5004, Name = "J. Caf\u00e9", Yours = true, Able = true, Floor = 1, I = 31, J = 45, Facing = 7,
                        Time = 40, TimeMax = 60, Health = 50, HealthMax = 55, Items = new[] { gun, new BattleItem { Key = 22, Name = "Smoke", Ammo = -1, AmmoMax = -1 } } },
                    new BattleSoldier { Key = 5, Name = "Host", Crouched = true, Facing = 255 },
                },
                Targets = new[] { new BattleTarget { Key = 9, Id = 5009, Name = "Unit", Floor = 0, I = 71, J = 13 } },
            };
        }

        internal static NetMessage Order(System.Guid id)
        {
            return new BattleOrderMsg
            {
                SessionId = id,
                Order = new BattleOrder { Epoch = id, Sequence = 7L, Round = 3, Action = BattleAction.Attack, Soldier = 4, Target = 9, Item = 21, Thing = 77, Mode = "burst", Force = true },
            };
        }

        internal static NetMessage Result(System.Guid id)
        {
            return new BattleResultMsg { SessionId = id, Epoch = id, Sequence = 7L, Code = BattleCode.Done, Floor = 1, I = 31, J = 45, Time = 16, Ammo = 15, Detail = "ok" };
        }
    }
}
