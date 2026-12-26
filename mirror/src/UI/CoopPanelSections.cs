// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace X2Coop.UI
{
    /// <summary>
    /// The one way for a feature to appear in the F6 panel. Call AddSection once at start-up
    /// (Runner.Awake is a good place); a section with a known title is replaced, so calling it
    /// again is harmless. draw runs inside a vertical GUILayout group in the panel's scrolling
    /// body, in 1080p units: use plain GUILayout.Label/Button and GUILayout.BeginHorizontal,
    /// no fixed positions and no scroll view of its own. visible is asked once per layout pass.
    /// A section that throws is reported once and then left out, so it cannot break the panel.
    /// </summary>
    public static partial class CoopPanel
    {
        private sealed class Section
        {
            public string Title;
            public Func<bool> Visible;
            public Action Draw;
            public bool Open, Shown, Broken;
        }

        private static readonly List<Section> Sections = new List<Section>();
        private static Vector2 _bodyScroll;
        private static float _bodyHeight;
        private static float _listHeight; // of the last layout pass, 0 while there is no section

        public static void AddSection(string title, Func<bool> visible, Action draw)
        {
            if (string.IsNullOrEmpty(title) || draw == null) { return; }
            Section s = Sections.Find(x => x.Title == title);
            if (s == null) { s = new Section { Title = title }; Sections.Add(s); }
            s.Visible = visible;
            s.Draw = draw;
            s.Broken = false;
        }

        /// <summary>Opens the window with this section unfolded.</summary>
        internal static void Show(string title)
        {
            Section s = Sections.Find(x => x.Title == title);
            if (s != null) { s.Open = true; }
            if (!_visible) { Toggle(); }
        }

        /// <summary>Draws the visible sections, each folded behind its title. They scroll when the window would leave the screen.</summary>
        private static void DrawSections()
        {
            // What is shown may only change on a layout pass, or IMGUI loses track of its groups.
            bool layout = Event.current.type == EventType.Layout;
            bool any = false;
            for (int i = 0; i < Sections.Count; i++)
            {
                Section s = Sections[i];
                if (layout)
                {
                    bool was = s.Shown;
                    s.Shown = !s.Broken && AskVisible(s);
                    if (was && !s.Shown && s.Open) { _dropFocus = true; } // it may have had a text field
                }
                any |= s.Shown;
            }
            if (layout)
            {
                // The rest is what was measured with the list of then: text, buttons, Details and the frame.
                float rest = _contentHeight - _listHeight + 34f;
                _listHeight = any ? PanelLayout.Sections(_bodyHeight, _screenHeight, _winRect.y, rest) : 0f;
            }
            if (!any) { return; }

            _bodyScroll = GUILayout.BeginScrollView(_bodyScroll, GUILayout.Height(_listHeight));
            GUILayout.BeginVertical();
            for (int i = 0; i < Sections.Count; i++)
            {
                Section s = Sections[i];
                if (!s.Shown) { continue; }
                bool open = s.Open;
                if (GUILayout.Button((open ? "-  " : "+  ") + s.Title)) { s.Open = !open; _dropFocus = true; }
                if (!open) { continue; }
                GUILayout.BeginVertical();
                try { s.Draw(); }
                catch (ExitGUIException) { throw; }
                catch (Exception ex)
                {
                    s.Broken = true;
                    Log.Exception("ui section " + s.Title, ex);
                }
                GUI.enabled = true;
                GUILayout.EndVertical();
            }
            GUILayout.EndVertical();
            if (Event.current.type == EventType.Repaint) { _bodyHeight = GUILayoutUtility.GetLastRect().height; }
            GUILayout.EndScrollView();
        }

        private static bool AskVisible(Section s)
        {
            try { return s.Visible == null || s.Visible(); }
            catch (Exception ex)
            {
                s.Broken = true;
                Log.Exception("ui section " + s.Title, ex);
                return false;
            }
        }
    }
}
