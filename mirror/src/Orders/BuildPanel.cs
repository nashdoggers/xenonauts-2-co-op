// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using UnityEngine;
using X2Coop.Net;

namespace X2Coop.Orders
{
    /// <summary>The "Base orders" section of the F6 panel: a switch for the host, a short list for the guest.</summary>
    internal static partial class BuildLink
    {
        private static Runtime.Runner _uiRunner;
        private static int _uiBase, _uiType;
        private static readonly CellQuestion Question = new CellQuestion();
        private static bool _uiTurned;
        private static Vector2 _typeScroll, _hireScroll;

        internal static void AttachPanel(Runtime.Runner runner)
        {
            _uiRunner = runner;
            UI.CoopPanel.AddSection("Base orders", PanelVisible, DrawPanel);
        }

        /// <summary>Also before the friend is there: the host may want to set this first.</summary>
        private static bool IsHost
        {
            get { return _uiRunner != null && _uiRunner.Transport != null && _uiRunner.Transport.CurrentRole == NetTransport.Role.Host; }
        }

        private static bool PanelVisible() { return IsHost || (GuestView != null && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active); }

        private static void DrawPanel()
        {
            if (IsHost)
            {
                bool on = GUILayout.Toggle(HostAllowed, " Let the guest build and hire with your money");
                if (on != HostAllowed) { HostAllowed = on; }
                GUILayout.Label(HostText ?? "Only you can demolish or fire.");
                return;
            }
            BuildViewMsg v = GuestView;
            if (v == null || v.Bases.Length == 0) { GUILayout.Label("No base yet."); return; }
            GUILayout.Label("Funds: " + Money(v.Funds) + ". The host's game decides.");
            if (!string.IsNullOrEmpty(GuestText)) { GUILayout.Label(GuestText); }
            if (GuestConfirm != null)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Build anyway"))
                {
                    BuildOrderMsg c = GuestConfirm;
                    Order(_uiRunner, new BuildOrderMsg
                    {
                        Action = c.Action, BaseKey = c.BaseKey, Target = c.Target, X = c.X, Y = c.Y, Turned = c.Turned, Confirmed = true,
                    });
                }
                if (GUILayout.Button("No")) { GuestConfirm = null; GuestText = null; }
                GUILayout.EndHorizontal();
            }

            int at = Array.FindIndex(v.Bases, b => b.Key == _uiBase);
            if (at < 0) { int own = BaseKey(Mirror.GuestScreens.ViewBase); at = Math.Max(0, Array.FindIndex(v.Bases, b => b.Key == own)); }
            BuildBase place = v.Bases[at];
            if (GUILayout.Button("Base: " + place.Name + (v.Bases.Length > 1 ? "  (next)" : string.Empty)))
            {
                place = v.Bases[(at + 1) % v.Bases.Length];
            }
            _uiBase = place.Key;

            bool free = !Waiting;
            _typeScroll = GUILayout.BeginScrollView(_typeScroll, GUILayout.Height(130f));
            foreach (BuildType t in v.Types)
            {
                GUI.enabled = t.Key != _uiType;
                if (GUILayout.Button(t.Name + "  " + Money(t.Cost) + (t.Hours > 0 ? "  " + Days(t.Hours) : string.Empty))) { _uiType = t.Key; }
            }
            GUI.enabled = true;
            GUILayout.EndScrollView();

            int type = Array.FindIndex(v.Types, t => t.Key == _uiType);
            if (type >= 0)
            {
                if (v.Types[type].Width != v.Types[type].Depth) { _uiTurned = GUILayout.Toggle(_uiTurned, " Turn the building"); }
                else { _uiTurned = false; }
                KeepAsking(v);
                DrawGrid(place, free);
            }

            GUILayout.Label("Hire for " + place.Name + ":");
            _hireScroll = GUILayout.BeginScrollView(_hireScroll, GUILayout.Height(110f));
            GUI.enabled = free;
            foreach (BuildHire h in v.Hires)
            {
                if (GUILayout.Button(h.Name + "  " + Money(h.Cost)))
                {
                    Order(_uiRunner, new BuildOrderMsg { Action = h.Action, BaseKey = place.Key, Target = h.Key, Quantity = 1 });
                }
            }
            GUI.enabled = true;
            GUILayout.EndScrollView();
        }

        private static void KeepAsking(BuildViewMsg v)
        {
            BuildCellsMsg c = GuestCells;
            float answered = c != null && c.BaseKey == _uiBase && c.TypeKey == _uiType ? _cellsAt : float.NegativeInfinity;
            if (Question.Due(_uiBase, _uiType, v.Revision, v.Funds, answered, Time.realtimeSinceStartup)) { AskCells(_uiRunner, _uiBase, _uiType); }
        }

#if X2COOP_PROBES
        /// <summary>What the open panel does for the dearest building, for runs that draw nothing.</summary>
        internal static void ProbeGrid(Runtime.Runner runner)
        {
            BuildViewMsg v = GuestView;
            if (v == null || v.Bases.Length == 0 || v.Types.Length == 0) { return; }
            _uiRunner = runner;
            _uiBase = v.Bases[0].Key;
            BuildType dear = v.Types[0];
            foreach (BuildType t in v.Types) { if (t.Cost > dear.Cost) { dear = t; } }
            _uiType = dear.Key;
            KeepAsking(v);
        }
#endif

        /// <summary>The base from above: # built, ~ being built, + where the chosen building may go.</summary>
        private static void DrawGrid(BuildBase place, bool free)
        {
            BuildCellsMsg c = GuestCells;
            if (c != null && (c.BaseKey != place.Key || c.TypeKey != _uiType || c.Cells.Length != place.Cells.Length)) { c = null; }
            GUILayout.Label(c == null ? "Asking where it fits..." : c.Reason.Length > 0 ? "Not possible: " + c.Reason : "Pick a + for its first corner.");
            for (int y = 0; y < place.Depth; y++)
            {
                GUILayout.BeginHorizontal();
                for (int x = 0; x < place.Width; x++)
                {
                    int i = y * place.Width + x;
                    bool fits = c != null && (c.Cells[i] & (_uiTurned ? 2 : 1)) != 0;
                    GUI.enabled = fits && free;
                    if (GUILayout.Button(place.Cells[i] == 1 ? "#" : place.Cells[i] == 2 ? "~" : fits ? "+" : " ", GUILayout.Width(34f)))
                    {
                        Order(_uiRunner, new BuildOrderMsg
                        {
                            Action = BuildAction.Construct, BaseKey = place.Key, Target = _uiType, X = (byte)x, Y = (byte)y, Turned = _uiTurned,
                        });
                    }
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
        }

        private static string Money(long v) { return "$" + v.ToString("N0"); }

        private static string Days(int hours) { return hours >= 24 ? Math.Round(hours / 24.0, 1) + " days" : hours + " h"; }
    }
}
