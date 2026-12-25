// Chungus integration: Nash Doggers. Not part of the upstream mod.
namespace X2Coop.Net
{
    /// <summary>What the host is looking at, so the guest knows why its own screen stands still. The numbers are on the wire.</summary>
    public enum HostPlace : byte
    {
        Unknown = 0,
        Map = 1,
        LoadingMission = 2,
        Battle = 3,
        MissionOver = 4,   // the end of the mission and its result screen
        LoadingMap = 5,
        Menu = 6,
    }

    /// <summary>H-&gt;G, each time it changes.</summary>
    public sealed class HostPlaceMsg : NetMessage
    {
        public HostPlace Place;

        public override MsgType Type => MsgType.HostPlace;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Place > HostPlace.Menu) { return false; }
            w.Put((byte)Place);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Place = (HostPlace)r.GetByte();
            if (Place > HostPlace.Menu) { r.Fail(); }
        }
    }
}
