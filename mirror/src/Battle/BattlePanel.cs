using System.Linq;
using UnityEngine;
using X2Coop.Net;

namespace X2Coop.Battle
{
    /// <summary>
    /// The "Battle" section of the F6 panel. Host: whether the guest may watch and command, who commands
    /// which soldier, and the end-turn wait. Guest: plain buttons for every order, for when clicking in
    /// the battle itself (BattleClicks) does not work.
    /// </summary>
    internal static class BattlePanel
    {
        private static readonly string[] Ways = { "Right", "Up right", "Up", "Up left", "Left", "Down left", "Down", "Down right" };

        private static int _soldier, _steps = 3;
        private static bool _force;

        internal static void Attach()
        {
            // The guest may have left the battle for its main menu while the host's list still comes in.
            UI.CoopPanel.AddSection("Battle", () => Hosting || (BattleRequests.Squad != null && BattleMirror.Watching), Draw);
        }

        private static bool Hosting
        {
            get
            {
                Runtime.Runner r = Runtime.Runner.Instance;
                return r != null && r.Transport != null && r.Transport.CurrentRole == NetTransport.Role.Host;
            }
        }

        private static void Draw()
        {
            if (!Hosting) { DrawGuest(BattleRequests.Squad); return; }
            DrawSwitches();
            if (BattleOrders.Bound) { DrawHost(BattleOrders.View); }
        }

        private static void DrawSwitches()
        {
            bool watch = GUILayout.Toggle(BattleSwitches.Watch, "Let the guest watch ground battles");
            if (watch != BattleSwitches.Watch) { BattleSwitches.SetWatch(watch); }
            bool command = GUILayout.Toggle(BattleSwitches.Command, "Let the guest command some of the soldiers");
            if (command != BattleSwitches.Command) { BattleSwitches.SetCommand(command); }
            if (BattleOrders.Bound) { return; }
            if (command)
            {
                int share = BattleSwitches.Share;
                GUILayout.Label("In a battle the guest gets " + BattleWords.Share(share) + ". You always keep at least one.");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Fewer")) { BattleSwitches.StepShare(-1); }
                if (GUILayout.Button("More")) { BattleSwitches.StepShare(1); }
                if (share != 0 && GUILayout.Button("Half each")) { BattleSwitches.ShareHalf(); }
                GUILayout.EndHorizontal();
            }
            GUILayout.Label(command ? "To pick who they are, open this again in the battle once it is your turn."
                : watch ? "The guest sees the battle and cannot touch anything." : "Off: the guest waits while you fight.");
        }

        private static void DrawHost(BattleSquadMsg v)
        {
            if (v == null) { return; }
            bool alone = BattleWatch.Blind;
            GUILayout.Label(alone ? "The guest does not see this battle, so you command everybody. Press a name to change who the guest gets once they are back."
                : "Press a name to change who commands that soldier. You cannot move the guest's; they carry a FRIEND tag.");
            foreach (BattleSoldier s in v.Soldiers)
            {
                if (GUILayout.Button(s.Name + ": " + (s.Yours ? "guest" : "you"))) { BattleOrders.SetOwner(s.Key, !s.Yours); }
            }
            GUILayout.Label(alone ? "The turn ends when you end it." : v.HostReady ? "Waiting for the guest to end the turn."
                : v.GuestReady ? "The guest is ready to end the turn." : "The turn ends when both players are ready.");
            if (!v.HostReady) { return; }
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Keep playing")) { BattleOrders.HostReady(false); }
            if (GUILayout.Button("End turn without waiting")) { BattleOrders.EndTurnNow(); }
            GUILayout.EndHorizontal();
        }

        private static void DrawGuest(BattleSquadMsg v)
        {
            if (v == null) { return; }
            BattleSoldier[] mine = v.Soldiers.Where(s => s.Yours).ToArray();
            GUILayout.Label(mine.Length == 0 ? BattleWords.NoSoldier
                : !v.PlayersTurn ? "Wait for your turn." : BattleRequests.Text ?? "Choose a soldier, then an order.");
            foreach (BattleSoldier s in mine)
            {
                string line = (s.Key == _soldier ? "> " : string.Empty) + s.Name + "  time " + s.Time + "/" + s.TimeMax
                    + "  health " + s.Health + "/" + s.HealthMax + (s.Able ? string.Empty : "  (out)");
                if (GUILayout.Button(line)) { _soldier = s.Key; }
            }
            int at = System.Array.FindIndex(mine, s => s.Key == _soldier && s.Able);
            bool on = GUI.enabled;
            GUI.enabled = on && v.PlayersTurn && !BattleRequests.Waiting;
            if (at >= 0) { DrawOrders(v, mine[at]); }
            if (GUILayout.Button(v.GuestReady ? "Keep playing" : v.HostReady ? "End turn (the host is ready)" : "End turn"))
            {
                BattleRequests.Ready(!v.GuestReady);
            }
            GUI.enabled = on;
        }

        private static void DrawOrders(BattleSquadMsg v, BattleSoldier s)
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(s.Crouched ? "Stand up" : "Crouch")) { BattleRequests.Crouch(s.Key, !s.Crouched); }
            if (GUILayout.Button("Fewer steps") && _steps > 1) { _steps--; }
            GUILayout.Label("Steps: " + _steps);
            if (GUILayout.Button("More steps") && _steps < 12) { _steps++; }
            GUILayout.EndHorizontal();
            Ring("Move", (i, j) => BattleRequests.Move(s.Key, s.Floor, s.I + i * _steps * 2, s.J + j * _steps * 2));
            Ring("Turn", (i, j) => BattleRequests.Turn(s.Key, s.Floor, s.I + i * 2, s.J + j * 2));
            Ring("Open", (i, j) => BattleRequests.Use(s.Key, s.Floor, s.I + i * 2, s.J + j * 2));
            _force = GUILayout.Toggle(_force, "Fire even with no chance to hit");
            foreach (BattleItem item in s.Items)
            {
                GUILayout.Label(item.Name + (item.Ammo >= 0 ? "  " + item.Ammo + "/" + item.AmmoMax : string.Empty));
                if (item.Ammo >= 0 && item.Ammo < item.AmmoMax && GUILayout.Button("Reload")) { BattleRequests.Reload(s.Key, item.Key); }
                foreach (BattleTarget t in v.Targets)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(t.Name);
                    for (int m = 0; m < item.Modes.Length; m++)
                    {
                        if (GUILayout.Button(item.Modes[m] + " (" + item.Costs[m] + ")")) { BattleRequests.Attack(s.Key, item.Key, item.Modes[m], t.Key, _force); }
                    }
                    GUILayout.EndHorizontal();
                }
            }
        }

        private static void Ring(string what, System.Action<int, int> go)
        {
            GUILayout.Label(what);
            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int n = row * 4; n < row * 4 + 4; n++)
                {
                    if (GUILayout.Button(Ways[n])) { go(BattleOrders.Around[n].i, BattleOrders.Around[n].j); }
                }
                GUILayout.EndHorizontal();
            }
        }
    }
}
