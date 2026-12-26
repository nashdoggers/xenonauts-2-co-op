using System;
using UnityEngine;
using X2Coop.Net;

namespace X2Coop.Battle
{
    /// <summary>
    /// Guest side of soldier orders: keeps the host's list and asks for one thing at a time. Nothing
    /// here changes a battle; a view shows <see cref="Squad"/> and calls Move, Attack and the rest.
    /// </summary>
    internal static class BattleRequests
    {
        private const float GiveUpAfter = 100f; // the host answers within its own 90 s limit

        /// <summary>The host's latest list, or null while there is no battle to take part in.</summary>
        internal static BattleSquadMsg Squad { get; private set; }

        /// <summary>The answer to the last order.</summary>
        internal static BattleResultMsg LastResult { get; private set; }

        /// <summary>One plain sentence about the last order, for the player.</summary>
        internal static string Text { get; private set; }

        /// <summary>Raised on the main thread when an order has been answered.</summary>
        internal static event Action<BattleResultMsg> Answered;

        private static long _waitingFor, _used;
        private static float _askedAt;
        private static BattleOrder _asked;

        internal static bool Waiting
        {
            get { return _waitingFor != 0 && Time.realtimeSinceStartup - _askedAt < GiveUpAfter; }
        }

        internal static bool Move(int soldier, int floor, int i, int j) { return Ask(BattleAction.Move, soldier, floor, i, j); }
        internal static bool Turn(int soldier, int floor, int i, int j) { return Ask(BattleAction.Turn, soldier, floor, i, j); }
        internal static bool Use(int soldier, int floor, int i, int j) { return Ask(BattleAction.Use, soldier, floor, i, j); }
        internal static bool Crouch(int soldier, bool down) { return Ask(down ? BattleAction.Crouch : BattleAction.Stand, soldier, 0, 0, 0); }

        internal static bool Reload(int soldier, int item)
        {
            return Ask(new BattleOrder { Action = BattleAction.Reload, Soldier = soldier, Item = item });
        }

        /// <summary>Shoot, throw, hit or heal someone on the host's list.</summary>
        internal static bool Attack(int soldier, int item, string mode, int target, bool force)
        {
            return Ask(new BattleOrder { Action = BattleAction.Attack, Soldier = soldier, Item = item, Mode = mode, Target = target, Force = force });
        }

        /// <summary>The same at a tile, for grenades and smoke.</summary>
        internal static bool AttackTile(int soldier, int item, string mode, int floor, int i, int j, bool force)
        {
            return Ask(new BattleOrder
            {
                Action = BattleAction.Attack, Soldier = soldier, Item = item, Mode = mode, Floor = floor, I = i, J = j, Force = force,
            });
        }

        private static bool Ask(BattleAction a, int soldier, int floor, int i, int j)
        {
            return Ask(new BattleOrder { Action = a, Soldier = soldier, Floor = floor, I = i, J = j });
        }

        /// <summary>The host is doing this for the guest right now, as far as the guest knows.</summary>
        internal static bool Asking(BattleAction what, int soldier) { return Waiting && _asked.Action == what && _asked.Soldier == soldier; }

        internal static bool Walking(int soldier) { return Asking(BattleAction.Move, soldier); }

        /// <summary>Breaks off the walk the host is carrying out for this soldier. False when there is none.</summary>
        internal static bool StopWalk(int soldier)
        {
            if (!Walking(soldier)) { return false; }
            var o = new BattleOrder { Action = BattleAction.Stop, Epoch = _asked.Epoch, Round = _asked.Round, Sequence = _asked.Sequence, Soldier = soldier };
            Log.Info("battle: asked to stop seq=" + o.Sequence);
            return Send(new BattleOrderMsg { Order = o });
        }

        internal static bool Ask(BattleOrder o)
        {
            BattleSquadMsg s = Squad;
            if (s == null || Waiting) { return false; }
            if (!s.PlayersTurn) { Text = Say(BattleCode.NotPlayersTurn); return false; }
            o.Epoch = s.Epoch;
            o.Round = s.Round;
            o.Sequence = Math.Max(_used, s.LastSequence) + 1;
            if (!BattleRules.WellFormed(o)) { Text = Say(BattleCode.BadOrder); return false; }
            // Noted before sending, so that no answer can come too early to be recognised.
            _waitingFor = o.Sequence;
            _asked = o;
            _askedAt = Time.realtimeSinceStartup;
            Text = "Asking the host...";
            Log.Info("battle: asked seq=" + o.Sequence + " " + o.Action + " soldier=" + o.Soldier);
            if (!Send(new BattleOrderMsg { Order = o }))
            {
                _waitingFor = 0;
                Text = "The order could not be sent.";
                return false;
            }
            _used = o.Sequence;
            return true;
        }

        /// <summary>The turn ends once the host is ready too. An order given afterwards takes it back.</summary>
        internal static bool Ready(bool ready)
        {
            BattleSquadMsg s = Squad;
            return s != null && s.PlayersTurn && Send(new BattleReadyMsg { Epoch = s.Epoch, Round = s.Round, Ready = ready });
        }

        internal static void OnSquad(BattleSquadMsg msg)
        {
            if (msg.Epoch == Guid.Empty)
            {
                Log.Info("battle: the host closed the list");
                Reset();
                return;
            }
            if (Squad == null || Squad.Epoch != msg.Epoch)
            {
                _waitingFor = _used = 0; // another battle: numbers start again
                LastResult = null;
                Text = null;
                Log.Info("battle: list received, soldiers=" + msg.Soldiers.Length + " targets=" + msg.Targets.Length);
            }
            Squad = msg;
        }

        internal static void OnResult(BattleResultMsg msg)
        {
            if (Squad == null || msg.Epoch != Squad.Epoch || msg.Sequence != _waitingFor) { return; }
            _waitingFor = 0;
            LastResult = msg;
            Text = Say(msg.Code);
            Log.Info("battle: answer seq=" + msg.Sequence + " " + msg.Code + " time=" + msg.Time + " ammo=" + msg.Ammo);
            Action<BattleResultMsg> tell = Answered;
            if (tell != null) { tell(msg); }
        }

        internal static void Reset()
        {
            Squad = null;
            LastResult = null;
            Text = null;
            _waitingFor = _used = 0;
        }

        internal static string Say(BattleCode code)
        {
            switch (code)
            {
                case BattleCode.Done: return "Done.";
                case BattleCode.Stopped: return "The soldier stopped early.";
                case BattleCode.OldBattle:
                case BattleCode.OldTurn:
                case BattleCode.Repeated: return "The battle has moved on. Try again.";
                case BattleCode.TooFast: return "Too many orders at once. Wait a moment.";
                case BattleCode.Busy: return "Still busy with the last order.";
                case BattleCode.NotPlayersTurn: return "It is not your turn.";
                case BattleCode.NotYours: return "The host commands that soldier.";
                case BattleCode.NotAble: return "That soldier cannot do this.";
                case BattleCode.NoPath: return "There is no way there.";
                case BattleCode.NotEnoughTime: return "Not enough time units.";
                case BattleCode.AlreadySo: return "Nothing to do.";
                case BattleCode.NoTarget: return "There is no target there.";
                case BattleCode.NoLineOfFire: return "No chance to hit from here.";
                case BattleCode.NoAmmo: return "Out of ammunition.";
                case BattleCode.NoSuchMode: return "The soldier cannot use that.";
                case BattleCode.Unknown: return "The host lost track of the order. Look before you order again.";
                case BattleCode.FriendsNear: return "Your own soldiers are in the blast. Click again to set it off anyway.";
                case BattleCode.NoRoom: return "It does not fit there.";
                case BattleCode.HostInPack: return "The host has a pack open. Try again in a moment.";
                case BattleCode.ItemGone: return "That item is not there any more.";
                case BattleCode.HostDeciding: return "The host is answering a question. Try again in a moment.";
                case BattleCode.TooFar: return "The soldier has to stand next to it.";
                default: return "The game refused the order.";
            }
        }

        private static bool Send(NetMessage msg)
        {
            Runtime.Runner r = Runtime.Runner.Instance;
            if (r == null) { return false; }
            msg.SessionId = r.SessionId;
#if X2COOP_PROBES
            if (BattleProbe.Fake) { msg.SessionId = BattleProbe.FakeSession; return BattleProbe.Ask(msg); }
#endif
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && r.Transport != null && r.Transport.CurrentRole == NetTransport.Role.Guest
                && r.Transport.Send(r.Transport.ServerPeerId, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }
    }
}
