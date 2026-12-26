// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;

namespace X2Coop.Net
{
    /// <summary>
    /// Who may send what, checked once per message before anything acts on it. The codec proves a
    /// message is well formed; this proves it came from the right side, from the one accepted
    /// partner, and at the right time.
    ///
    /// A NEW MESSAGE TYPE MUST BE ADDED TO <see cref="SentBy"/> - FuzzTests fails until it is.
    /// Numbers stand for types that arrive with other branches.
    /// </summary>
    internal static class MsgRules
    {
        internal enum Sender : byte { Unknown = 0, Host = 1, Guest = 2, Both = 3 }

        /// <summary>Peers that may hold a connection to the host at once (one plays; the rest are being refused).</summary>
        internal const int MaxPeers = 8;

        /// <summary>Sent just before Hello by a guest that lost its connection.</summary>
        internal const MsgType SeatClaim = (MsgType)100;

        internal static Sender SentBy(MsgType t)
        {
            switch (t)
            {
                case MsgType.Hello:
                case MsgType.GuestReady:
                case MsgType.ResyncReq:
                case MsgType.HashResp:
                case MsgType.ResearchOrder:
                case (MsgType)41:   // EngineeringOrder
                case (MsgType)45:   // TimeRequest
                case (MsgType)56:   // AircraftOrder
                case (MsgType)61:   // BuildOrder
                case (MsgType)63:   // BuildCellsReq
                case (MsgType)76:   // BattleOrder
                case (MsgType)78:   // BattleReady
                case (MsgType)81:   // RenameOrder
                case SeatClaim:
                case (MsgType)111:  // DriftReport
                case (MsgType)113:  // ReportLines
                    return Sender.Guest;
                case MsgType.HelloAck:
                case MsgType.SaveOffer:
                case MsgType.SaveChunk:
                case MsgType.StateDelta:
                case MsgType.PosDelta:
                case MsgType.HashReq:
                case MsgType.ResearchView:
                case MsgType.ResearchReceipt:
                case (MsgType)40:   // EngineeringView
                case (MsgType)42:   // EngineeringReceipt
                case (MsgType)46:   // TimeReceipt
                case (MsgType)47:   // TimeState
                case (MsgType)52:   // ClockNotice
                case (MsgType)55:   // AircraftView
                case (MsgType)57:   // AircraftReceipt
                case (MsgType)60:   // BuildView
                case (MsgType)62:   // BuildReceipt
                case (MsgType)64:   // BuildCells
                case (MsgType)65:   // BattleCues
                case (MsgType)68:   // BattleBlasts
                case (MsgType)66:   // BattleGoals
                case (MsgType)67:   // BattleTalk
                case (MsgType)75:   // BattleSquad
                case (MsgType)77:   // BattleResult
                case (MsgType)80:   // HostPlace
                case (MsgType)90:   // AirCombatStatus
                case (MsgType)91:   // AirCombatFrame
                case (MsgType)101:  // CampaignEnd
                case (MsgType)102:  // ShowPopup
                case (MsgType)110:  // DriftCheck
                case (MsgType)112:  // DriftStatus
                case (MsgType)114:  // ReportReceipt
                    return Sender.Host;
                case MsgType.SessionNotice:
                case MsgType.Ping:
                case MsgType.Pong:
                case (MsgType)50:   // MapPing
                case (MsgType)51:   // ChatLine
                case (MsgType)79:   // BattlePing
                    return Sender.Both;
                default:
                    return Sender.Unknown;
            }
        }

        /// <summary>
        /// Null when the message may be acted on, else why not.
        /// <paramref name="partner"/> is the accepted guest (on the host) or the host (on the guest), -1 for none.
        /// </summary>
        internal static string Refuse(bool isHost, int peer, int partner, Guid session, NetMessage msg)
        {
            if (msg == null) { return "no message"; }
            Sender by = SentBy(msg.Type);
            if (by == Sender.Unknown) { return "type has no sender rule"; }
            if ((by & (isHost ? Sender.Guest : Sender.Host)) == 0) { return "wrong direction"; }
            if (msg.Type == MsgType.Ping || msg.Type == MsgType.Pong) { return null; }
            if (isHost && (msg.Type == MsgType.Hello || msg.Type == SeatClaim)) { return null; } // SessionHost decides who gets the seat
            if (partner < 0 || peer != partner) { return "not from the accepted player"; }

            var ack = msg as HelloAckMsg;
            if (ack != null) { return ack.Accepted && ack.SessionId == Guid.Empty ? "accept without a session" : null; }
            var notice = msg as SessionNoticeMsg;
            if (notice != null)
            {
                if ((notice.Notice == SessionNoticeKind.GuestMirrorLost) != isHost) { return "notice from the wrong side"; }
                if (notice.Notice == SessionNoticeKind.HostEnded) { return null; } // may come before the join is answered
            }
            return session == Guid.Empty ? "no session yet" : null;
        }
    }
}
