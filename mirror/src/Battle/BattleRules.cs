using System;

namespace X2Coop.Battle
{
    /// <summary>What a guest can ask one of its soldiers to do. Values are on the wire: never renumber.</summary>
    public enum BattleAction : byte
    {
        None = 0,
        Move = 1,    // to a tile
        Turn = 2,    // to face a tile
        Crouch = 3,
        Stand = 4,
        Attack = 5,  // shoot, throw, hit or heal: an item, one of its modes, and a target or tile
        Reload = 6,  // the item in hand, or a named one
        Use = 7,     // door, teleporter or object at a tile next to the soldier
        Equip = 8,   // take the named item in the other hand
        Reserve = 9, // keep enough time units for a fire mode, or for BattleRules.CrouchMode
        Release = 10, // stop keeping time units
        WatchOn = 11, // the named weapon may fire at what moves in the enemy's turn
        WatchOff = 12,
        Focus = 13,  // focus the mind (lowers stress)
        Extract = 14, // leave the battle for good, where the game offers it
        Stop = 15,   // break off the walk with this sequence number; the walk's own answer is the answer
        Carry = 16,  // move the item Thing to the place Mode (see BattlePlaces)
    }

    /// <summary>The host's answer. Values are on the wire: never renumber.</summary>
    public enum BattleCode : byte
    {
        None = 0,            // no answer yet; never sent
        Done = 1,
        Stopped = 2,         // started, then the game cut it short (an enemy came into view, reaction fire)
        BadOrder = 10,
        OldBattle = 11,      // other battle or session
        OldTurn = 12,
        Repeated = 13,       // sequence number already used
        TooFast = 14,
        Busy = 15,           // the last order is still running, or the soldier is
        NotPlayersTurn = 16,
        NotYours = 17,       // unknown soldier, or one the host commands
        NotAble = 18,        // dead, knocked out, or this unit cannot do that
        NoPath = 19,
        NotEnoughTime = 20,
        AlreadySo = 21,      // already there, already crouched, magazine full
        NoTarget = 22,       // not in sight, or nothing at that tile
        NoLineOfFire = 23,
        NoAmmo = 24,
        NoSuchMode = 25,     // the soldier has no such item or fire mode
        GameRefused = 26,
        Unknown = 27,        // the host lost track of it: look before ordering again
        TooFar = 28,         // stand next to it first
        FriendsNear = 29,    // the blast would reach own soldiers: asked again with Force it goes off
        NoRoom = 30,         // the item does not fit in that place
        HostInPack = 31,     // the host has a pack open; the game knows only one at a time
        ItemGone = 32,       // neither on the soldier nor at their feet
        HostDeciding = 33,   // the host has a yes/no box open
    }

    /// <summary>One order as sent. Every field comes from the other PC and is only a request.</summary>
    public struct BattleOrder
    {
        public Guid Epoch;
        public long Sequence;
        public int Round;
        public BattleAction Action;
        public int Soldier;   // key from the host's list
        public int Target;    // key from the host's list, 0 = use the tile
        public int Item;      // key from the host's list, 0 = the item in hand
        public int Thing;     // the host's number for a door or object, 0 = go by the tile
        public int Floor, I, J;
        public string Mode;   // fire mode id from the host's list
        public bool Force;    // fire even with no chance to hit
    }

    /// <summary>Where a soldier can have an item. The words are on the wire: never change them.</summary>
    internal static class BattlePlaces
    {
        internal const string Hand = "hand", Other = "other", Belt = "belt", Pack = "pack", Ground = "ground";

        /// <summary>Not a place: takes the magazine out of a weapon, to wherever there is room for it.</summary>
        internal const string Unload = "unload";

        /// <summary>A choice of the pack window only, never sent: it asks for a reload with this magazine.</summary>
        internal const string Load = "load";

        internal static readonly string[] OnSoldier = { Hand, Other, Belt, Pack }, All = { Hand, Other, Belt, Pack, Ground };

        internal static bool Known(string place) { return place == Unload || Array.IndexOf(All, place) >= 0; }

        internal static bool IsHand(string place) { return place == Hand || place == Other; }

        /// <summary>What can be done with an item that is here.</summary>
        internal static System.Collections.Generic.List<string> From(string place, bool loaded)
        {
            var to = new System.Collections.Generic.List<string>();
            foreach (string p in All) { if (p != place) { to.Add(p); } }
            if (loaded && place != Ground) { to.Add(Unload); }
            return to;
        }
    }

    /// <summary>The parts of guest orders that need no game types, so they can be tested offline.</summary>
    internal static class BattleRules
    {
        internal const int MaxModeChars = 96;
        internal const int MaxCoordinate = 2048;

        /// <summary>Stands for crouching where an order names a fire mode to keep time for.</summary>
        internal const string CrouchMode = "crouch";

        /// <summary>True when the fields this action needs are present and in range.</summary>
        /// <summary>May this message break off the running order? Only a walk, by its own number, in the same battle.</summary>
        internal static bool Stops(BattleOrder stop, BattleOrder running)
        {
            return stop.Action == BattleAction.Stop && running.Action == BattleAction.Move && stop.Epoch == running.Epoch
                && stop.Sequence == running.Sequence && stop.Soldier == running.Soldier;
        }

        internal static bool WellFormed(BattleOrder o)
        {
            if (o.Sequence <= 0 || o.Soldier <= 0 || o.Target < 0 || o.Item < 0 || o.Thing < 0) { return false; }
            if (o.Mode != null && o.Mode.Length > MaxModeChars) { return false; }
            switch (o.Action)
            {
                case BattleAction.Crouch:
                case BattleAction.Stand:
                case BattleAction.Reload:
                case BattleAction.Release:
                case BattleAction.Focus:
                case BattleAction.Extract:
                    return true;
                case BattleAction.Carry:
                    return o.Thing > 0 && BattlePlaces.Known(o.Mode);
                case BattleAction.Equip:
                case BattleAction.WatchOn:
                case BattleAction.WatchOff:
                    return o.Item > 0;
                case BattleAction.Reserve:
                    return o.Mode == CrouchMode || (!string.IsNullOrEmpty(o.Mode) && o.Item > 0);
                case BattleAction.Move:
                case BattleAction.Turn:
                case BattleAction.Use:
                    return TileInRange(o);
                case BattleAction.Attack:
                    return !string.IsNullOrEmpty(o.Mode) && (o.Target > 0 || TileInRange(o));
                default:
                    return false;
            }
        }

        private static bool TileInRange(BattleOrder o)
        {
            return o.Floor >= 0 && o.Floor < 32 && o.I >= 0 && o.I < MaxCoordinate && o.J >= 0 && o.J < MaxCoordinate;
        }

        /// <summary>Which of the eight neighbours (BattleOrders.Around) lies nearest to this direction; -1 = none.</summary>
        internal static int Octant(int i, int j)
        {
            if (i == 0 && j == 0) { return -1; }
            return ((int)Math.Round(Math.Atan2(j, i) / (Math.PI / 4)) + 8) % 8;
        }

        /// <summary>
        /// The host clicked something for a soldier the guest commands. Not refused: what the game does by itself,
        /// the guest's own orders (and the steps the game adds to a running one), and anything outside the player's turn.
        /// </summary>
        internal static bool HostMayNot(bool clicked, bool guestCommands, bool guestOrder, bool orderRuns, bool playersTurn)
        {
            return clicked && guestCommands && !guestOrder && !orderRuns && playersTurn;
        }

        /// <summary>
        /// First split of a squad in its own order. The guest gets the last ones: as many as the host chose,
        /// or half when it chose nothing (0), the odd soldier staying with the host. The host always keeps one.
        /// </summary>
        internal static bool GuestOwnsByDefault(int index, int count, int share)
        {
            int his = share <= 0 ? count / 2 : Math.Min(share, count - 1);
            return index >= count - his && index < count;
        }
    }

    /// <summary>
    /// Admits orders for one battle in one session: right battle, a new sequence number, and not too
    /// many. A number is used up only by an order that gets past all three.
    /// </summary>
    internal sealed class OrderGate
    {
        internal const double Burst = 6, PerSecond = 3;

        private readonly Guid _epoch;
        private double _tokens = Burst, _last = double.NaN;

        internal OrderGate(Guid epoch) { _epoch = epoch; }

        internal long LastSequence { get; private set; }

        internal BattleCode Admit(Guid epoch, long sequence, double now)
        {
            if (!double.IsNaN(_last) && now > _last) { _tokens = Math.Min(Burst, _tokens + (now - _last) * PerSecond); }
            _last = now;
            if (_tokens < 1) { return BattleCode.TooFast; } // counted first, so junk cannot be free
            _tokens -= 1;
            if (epoch != _epoch) { return BattleCode.OldBattle; }
            if (sequence <= LastSequence) { return BattleCode.Repeated; }
            LastSequence = sequence;
            return BattleCode.None;
        }
    }

    /// <summary>
    /// What the host allows the guest in ground battles. Nobody can click in a battle they cannot see,
    /// so commanding brings watching with it, and goes when watching goes.
    /// </summary>
    internal sealed class HostChoices
    {
        private readonly Func<bool> _watchAtStart, _commandAtStart;
        private bool? _watch, _command;
        private int _share;

        internal const int MaxShare = 16;

        internal HostChoices(Func<bool> watchAtStart, Func<bool> commandAtStart, int share = 0)
        {
            SetShare(share);
            _watchAtStart = watchAtStart;
            _commandAtStart = commandAtStart;
        }

        internal bool Watch { get { return _watch ?? _watchAtStart(); } }

        internal bool Command { get { return _command ?? _commandAtStart(); } }

        /// <summary>How many soldiers the guest gets when a battle begins; 0 is half of them.</summary>
        internal int Share { get { return _share; } }

        internal void SetShare(int soldiers) { _share = Math.Max(0, Math.Min(MaxShare, soldiers)); }

        /// <summary>The panel's Fewer and More. From "half" both begin at three.</summary>
        internal void StepShare(int by) { _share = _share == 0 ? 3 : Math.Max(1, Math.Min(MaxShare, _share + by)); }

        internal void SetWatch(bool on)
        {
            _watch = on;
            if (!on) { _command = false; }
        }

        internal void SetCommand(bool on)
        {
            _command = on;
            if (on) { _watch = true; }
        }
    }

    /// <summary>
    /// Orders a guest has clicked but not sent yet: the host takes one at a time. When an order fails,
    /// what the same soldier was to do next is dropped, since it was meant to follow from it.
    /// </summary>
    internal sealed class OrderQueue
    {
        internal const int Max = 4;

        private readonly System.Collections.Generic.List<BattleOrder> _list = new System.Collections.Generic.List<BattleOrder>();

        internal int Count { get { return _list.Count; } }

        /// <summary>All of them or none: half of "walk there and shoot" is not what was clicked.</summary>
        internal bool Add(params BattleOrder[] orders)
        {
            if (_list.Count + orders.Length > Max) { return false; }
            _list.AddRange(orders);
            return true;
        }

        internal bool Next(out BattleOrder o)
        {
            o = default(BattleOrder);
            if (_list.Count == 0) { return false; }
            o = _list[0];
            _list.RemoveAt(0);
            return true;
        }

        /// <summary>The order this soldier was carrying out has been answered.</summary>
        internal void Answered(int soldier, BattleCode code)
        {
            if (!GoesOn(code)) { _list.RemoveAll(o => o.Soldier == soldier); }
        }

        /// <summary>The soldier is where, and holds what, its next order expects.</summary>
        internal static bool GoesOn(BattleCode code) { return code == BattleCode.Done || code == BattleCode.AlreadySo; }

        internal void Clear() { _list.Clear(); }
    }

    /// <summary>The turn ends only when both players have said so for this round.</summary>
    internal sealed class TurnVote
    {
        internal int Round { get; private set; } = -1;
        internal bool Host { get; private set; }
        internal bool Guest { get; private set; }

        internal void Begin(int round)
        {
            if (round == Round) { return; }
            Round = round;
            Host = Guest = false;
        }

        internal void SetHost(bool ready) { Host = ready; }

        /// <summary>The host plays on after its End turn: that takes it back. False when there was nothing to take back.</summary>
        internal bool HostOrdered()
        {
            bool was = Host;
            Host = false;
            return was;
        }

        /// <summary>False when the message is about another round.</summary>
        internal bool SetGuest(int round, bool ready)
        {
            if (round != Round) { return false; }
            Guest = ready;
            return true;
        }

        /// <summary>The guest gave an order that runs or was over at once: still busy after all. False for a refused one.</summary>
        internal bool Ordered(BattleCode code)
        {
            if (code != BattleCode.None && code != BattleCode.Done) { return false; }
            Guest = false;
            return true;
        }

        /// <summary>A guest without a soldier who can act does not hold up the turn.</summary>
        internal bool MayEnd(bool guestCanAct) { return Host && (Guest || !guestCanAct); }
    }
}
