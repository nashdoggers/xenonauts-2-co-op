// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Globalization;
using System.Net;
using X2Coop.Net;

namespace X2Coop.UI
{
    /// <summary>
    /// The panel's sentences for refusals and lost connections, and the check of the typed
    /// address. No UnityEngine here, so the unit tests link it. Nothing returns the address.
    /// </summary>
    internal static class CoopPanelText
    {
        internal const string Example = "26.x.x.x";
        /// <summary>Why the guest's screen stands still while the host is on another one.</summary>
        internal static void HostAt(X2Coop.Net.HostPlace place, out string title, out string help)
        {
            help = "You do not have to do anything. Your game follows by itself.";
            switch (place)
            {
                case X2Coop.Net.HostPlace.LoadingMission: title = "Your friend is loading a mission."; return;
                case X2Coop.Net.HostPlace.LoadingMap: title = "Your friend is loading the world map."; return;
                case X2Coop.Net.HostPlace.MissionOver:
                    title = "The mission is over. Your friend is on the mission complete screen.";
                    return;
                case X2Coop.Net.HostPlace.Map: title = "Your friend is back on the world map. You are next."; return;
                case X2Coop.Net.HostPlace.Menu:
                    title = "Your friend is in the main menu.";
                    help = "The map stands still until they open the campaign again. Then it updates by itself.";
                    return;
                case X2Coop.Net.HostPlace.Battle:
                    title = "Your friend is in the mission.";
                    help = "If you can join them, that happens by itself. If not, the map updates when they are back.";
                    return;
                default:
                    title = "Your friend is in a battle or a menu.";
                    help = "The map stands still until they are back. Then it updates by itself.";
                    return;
            }
        }

        internal const string OwnCampaignOpen = "Save your own campaign and go to the main menu first. Then press Join.";

        /// <summary>
        /// Splits "address" or "address:port". On false, problem says in one sentence what to fix.
        /// Digits and dots must be a complete IPv4 address, because .NET would accept "26.1" too.
        /// </summary>
        internal static bool TryReadAddress(string typed, int defaultPort, out string host, out int port, out string problem)
        {
            host = null;
            port = defaultPort;
            string s = (typed ?? string.Empty).Trim();
            if (s.Length == 0)
            {
                problem = "Type your friend's Radmin VPN address first. It looks like " + Example + ".";
                return false;
            }
            int colon = s.IndexOf(':');
            if (colon >= 0 && s.IndexOf(':', colon + 1) >= 0)
            {
                problem = "Use the address with four numbers and dots, like " + Example + ".";
                return false;
            }
            if (colon >= 0)
            {
                string p = s.Substring(colon + 1).Trim();
                s = s.Substring(0, colon).Trim();
                if (!int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                {
                    port = defaultPort;
                    problem = "The part after the colon must be a port number from 1 to 65535. You can also leave it out.";
                    return false;
                }
            }
            bool letters = false;
            foreach (char c in s)
            {
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                letters |= letter;
                if (!letter && !(c >= '0' && c <= '9') && c != '.' && c != '-' && c != '_')
                {
                    problem = "The address has a character that does not belong there. Type only the address, like " + Example + ".";
                    return false;
                }
            }
            if (letters) // a PC name on the home network
            {
                host = s;
                problem = null;
                return true;
            }
            string[] parts = s.Split('.');
            var b = new byte[4];
            bool ok = parts.Length == 4;
            for (int i = 0; ok && i < 4; i++)
            {
                ok = byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out b[i]);
            }
            if (!ok)
            {
                problem = "That address is not complete. It has four numbers from 0 to 255 with dots between them.";
                return false;
            }
            var ip = new IPAddress(b);
            if (!PeerFilter.Allowed(ip))
            {
                problem = "That is not a Radmin VPN or home network address. Radmin VPN addresses start with 26.";
                return false;
            }
            host = ip.ToString(); // also drops leading zeros, which .NET would read as octal
            problem = null;
            return true;
        }

        /// <summary>Why the host said no, and what to do. detail is SessionParity's text.</summary>
        internal static void Refusal(HelloRejectReason reason, string detail, out string title, out string help)
        {
            string mine, theirs;
            switch (reason)
            {
                case HelloRejectReason.NotOnStrategy:
                    title = "Your friend is not on the world map yet.";
                    help = "Stay here. You join automatically once they have opened their campaign or finished their battle.";
                    return;
                case HelloRejectReason.SessionFull:
                    title = "Another player is already in this game.";
                    help = "Only one friend can join. If it was you before a lost connection, wait 30 seconds and press Try again.";
                    return;
                case HelloRejectReason.PackMismatch:
                    title = "You and your friend do not use the same mods.";
                    help = "Switch on the same mods, in the same versions, on both PCs. Then restart both games.";
                    if (detail != null && detail.Contains("guest-only=[]")) { help = "Your friend has a mod that you do not have. " + help; }
                    else if (detail != null && detail.Contains("host-only=[]")) { help = "You have a mod that your friend does not have. " + help; }
                    return;
                case HelloRejectReason.VersionMismatch:
                    if (Versions(detail, "mod version ", out mine, out theirs))
                    {
                        title = "You have different versions of the co-op mod.";
                        help = "You have " + mine + ", your friend has " + theirs + ". Install the same version on both PCs.";
                    }
                    else if (Versions(detail, "game version ", out mine, out theirs))
                    {
                        title = "You have different versions of Xenonauts 2.";
                        help = "You have " + mine + ", your friend has " + theirs + ". Update both games.";
                    }
                    else
                    {
                        title = "Your game or mod does not match your friend's.";
                        help = "Update Xenonauts 2 and the co-op mod to the same version on both PCs.";
                    }
                    return;
                default:
                    title = "Your friend's game refused the connection.";
                    help = "Check that both of you have the same version of the game and the co-op mod.";
                    return;
            }
        }

        // "mod version A != B": A is the guest's, B is the host's.
        private static bool Versions(string detail, string start, out string mine, out string theirs)
        {
            mine = theirs = null;
            if (detail == null || !detail.StartsWith(start, StringComparison.Ordinal)) { return false; }
            int cut = detail.IndexOf(" != ", StringComparison.Ordinal);
            if (cut < start.Length) { return false; }
            mine = detail.Substring(start.Length, cut - start.Length);
            theirs = detail.Substring(cut + 4);
            return mine.Length > 0 && theirs.Length > 0;
        }

        /// <summary>A dial that never became a session. reason is LiteNetLib's DisconnectReason name.</summary>
        internal static void DialFailed(string reason, out string title, out string help)
        {
            switch (reason)
            {
                case "ConnectionRejected":
                    title = "Your friend's game refused the connection.";
                    help = "Both of you need the same version of the co-op mod, and Radmin VPN or the same home network.";
                    return;
                case "DisconnectPeerCalled": // we hung up: SessionClient does that when a campaign is open here
                    title = "You still have your own campaign open.";
                    help = OwnCampaignOpen;
                    return;
                case "UnknownHost":
                    title = "That address was not found.";
                    help = "Type the address that Radmin VPN shows for your friend. It looks like " + Example + ".";
                    return;
                case "HostUnreachable":
                case "NetworkUnreachable":
                    title = "There is no way to reach that address.";
                    help = "Check that Radmin VPN is running on both PCs and that you are in the same Radmin network.";
                    return;
                case "RemoteConnectionClose":
                    title = "Your friend's game closed the connection.";
                    help = "Ask your friend to press Host again, then press Join.";
                    return;
                default:
                    title = "Could not reach your friend.";
                    help = "Check the address, that your friend has pressed Host, and that Radmin VPN is connected on both PCs."
                        + " A firewall that blocks Xenonauts 2 can also cause this.";
                    return;
            }
        }

        /// <summary>A session that ended without a goodbye from the host.</summary>
        internal static void SessionLost(string reason, out string title, out string help)
        {
            title = reason == "RemoteConnectionClose" ? "Your friend's game closed the connection." : "Connection lost.";
            help = "Press Join to connect again.";
        }

        /// <summary>The host said goodbye. Before the map was loaded this is also how the host drops a join that took too long.</summary>
        internal static void SessionEnded(bool hadMap, out string title, out string help)
        {
            title = "Your friend's game ended the session.";
            help = hadMap
                ? "Press Join when they are hosting again."
                : "If your friend did not stop it, loading took too long. Press Join to try again.";
        }
    }
}
