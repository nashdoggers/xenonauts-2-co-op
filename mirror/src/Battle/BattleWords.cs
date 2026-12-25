using System.Collections.Generic;
using X2Coop.Net;

namespace X2Coop.Battle
{
    /// <summary>The line a commanding guest reads at the top of the battle. No game types, so it is tested offline.</summary>
    internal static class BattleWords
    {
        internal const string NoSoldier = "You command no soldier right now. The host can give you one.";

        internal static string Status(BattleSquadMsg s, bool asking, int queued)
        {
            var able = new List<string>();
            int mine = 0;
            foreach (BattleSoldier x in s.Soldiers)
            {
                if (!x.Yours) { continue; }
                mine++;
                if (x.Able) { able.Add(x.Name); }
            }
            if (mine == 0) { return NoSoldier; }
            if (!s.PlayersTurn) { return "Wait for your turn."; }
            if (asking) { return "Asking the host..." + (queued > 0 ? " (" + queued + " more to come)" : string.Empty); }
            if (able.Count == 0) { return "None of your soldiers can act. The host ends the turn."; }
            if (s.GuestReady) { return "You ended your turn. Waiting for the host. Press End turn again to keep playing."; }
            return (s.HostReady ? "Your turn. The host is waiting for you. " : "Your turn. ") + "You command " + Names(able) + ".";
        }

        /// <summary>How many soldiers the guest gets, for the host's panel.</summary>
        internal static string Share(int soldiers)
        {
            return soldiers <= 0 ? "half of the soldiers" : soldiers == 1 ? "1 soldier" : soldiers + " soldiers";
        }

        /// <summary>The host clicked a soldier the guest commands.</summary>
        internal static string NotYours(string name)
        {
            return "Your friend commands " + (string.IsNullOrEmpty(name) ? "that soldier" : name) + ". To take over, press F6 and open Battle.";
        }

        internal static string Place(string place)
        {
            switch (place)
            {
                case BattlePlaces.Hand: return "In hand";
                case BattlePlaces.Other: return "In the other hand";
                case BattlePlaces.Belt: return "On the belt";
                case BattlePlaces.Pack: return "In the backpack";
                default: return "On the ground here";
            }
        }

        /// <summary>A button in the pack window. A cost below 0 is not known, 0 is free.</summary>
        internal static string Carry(string to, float cost)
        {
            string what = to == BattlePlaces.Hand ? "Hand" : to == BattlePlaces.Other ? "Other hand" : to == BattlePlaces.Belt ? "Belt"
                : to == BattlePlaces.Pack ? "Backpack" : to == BattlePlaces.Unload ? "Unload" : to == BattlePlaces.Load ? "Load" : "Drop";
            return cost <= 0f ? what : what + " " + (int)System.Math.Ceiling(cost);
        }

        private static string Names(List<string> all)
        {
            if (all.Count == 1) { return all[0]; }
            if (all.Count <= 3) { return string.Join(", ", all.GetRange(0, all.Count - 1).ToArray()) + " and " + all[all.Count - 1]; }
            return all[0] + ", " + all[1] + " and " + (all.Count - 2) + " more";
        }
    }
}
