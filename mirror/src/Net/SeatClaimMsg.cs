// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;

namespace X2Coop.Net
{
    /// <summary>
    /// G->H, sent just before Hello: a random number made once per game run. When the host still
    /// holds a seat for the same number, the newcomer is the guest it lost and gets the seat back
    /// at once. Never logged. Like all our traffic it is unencrypted.
    /// </summary>
    public sealed class SeatClaimMsg : NetMessage
    {
        public Guid Token;

        public override MsgType Type => MsgType.SeatClaim;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(Token);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Token = r.GetGuid();
        }
    }
}
