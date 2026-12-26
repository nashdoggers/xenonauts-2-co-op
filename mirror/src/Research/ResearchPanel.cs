using UnityEngine;
using X2Coop.Net;

namespace X2Coop.Research
{
    /// <summary>The research part of the F6 window: the host's box, or the guest's list.</summary>
    internal static class ResearchPanel
    {
        private static int _asking; // the project whose switch has to be confirmed

        /// <summary>The host's box is always there, the guest's list once the host has sent it.</summary>
        internal static bool Visible(bool hosting, bool inSession)
        {
            bool there = hosting || (inSession && ResearchLink.GuestView != null);
            if (!there) { _asking = 0; } // Draw does not run then, and an open question must not wait for the next session
            return there;
        }

        /// <summary>Draws the section and returns how much taller the window must be for it.</summary>
        internal static float Draw(bool hosting, bool inSession, GUIStyle hint)
        {
            if (hosting) { return DrawHost(hint); }
            ResearchViewMsg v = inSession ? ResearchLink.GuestView : null;
            return v != null ? DrawGuest(v, hint) : 0f;
        }

        private static float DrawHost(GUIStyle hint)
        {
            ResearchLink.HostAllows = GUILayout.Toggle(ResearchLink.HostAllows, " Guest can choose research");
            string text = ResearchLink.HostText;
            if (text == null) { return 24f; }
            GUILayout.Label(text, hint);
            return 44f;
        }

        private static float DrawGuest(ResearchViewMsg v, GUIStyle hint)
        {
            GUILayout.Label(ResearchLink.GuestText ?? "Research: pick a project. The host's game decides.");
            bool ready = !ResearchLink.Waiting && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active;
            int asking = System.Array.IndexOf(v.Keys, _asking);
            int active = System.Array.IndexOf(v.Keys, v.Active);
            if (asking < 0 || active < 0 || asking == active) { _asking = 0; }
            if (_asking != 0)
            {
                GUILayout.Label("Switch to " + v.Names[asking] + "? " + v.Names[active] + " is cancelled and loses its progress.");
                GUILayout.BeginHorizontal();
                GUI.enabled = ready;
                if (GUILayout.Button("Switch")) { _asking = 0; ResearchLink.Order(v.Keys[asking]); }
                GUI.enabled = true;
                if (GUILayout.Button("Keep")) { _asking = 0; }
                GUILayout.EndHorizontal();
                return 110f;
            }
            for (int i = 0; i < v.Keys.Length; i++)
            {
                GUI.enabled = ready && i != active;
                if (GUILayout.Button(i == active ? v.Names[i] + "  (now)" : v.Names[i]))
                {
                    if (active < 0) { ResearchLink.Order(v.Keys[i]); } else { _asking = v.Keys[i]; }
                }
            }
            GUI.enabled = true;
            return 200f;
        }
    }
}
