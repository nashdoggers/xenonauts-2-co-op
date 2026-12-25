using System.Collections.Generic;
using UnityEngine;

namespace X2Coop.Social
{
    /// <summary>Draws pings and chat over the game with IMGUI. Sizes are for a 1080p screen and scale with its height.</summary>
    internal static class SocialView
    {
        // ---- look: change these freely ----
        private static readonly Color HostColour = new Color(1f, 0.76f, 0.22f);   // amber
        private static readonly Color GuestColour = new Color(0.33f, 0.86f, 1f);  // cyan
        private static readonly Color NoteColour = new Color(0.78f, 0.78f, 0.78f);
        private static readonly Color Backing = new Color(0f, 0f, 0f, 0.55f);
        private const float ChatLeft = 14f;
        private const float ChatBottom = 198f;    // gap between the chat and the bottom of the screen
        private const float ChatWidth = 480f;
        private const int ChatFont = 15;
        private const int LinesShown = 6;         // while playing
        private const int LinesTyping = 12;       // while the chat line is open
        private const float LineSeconds = 14f;
        private const float FadeSeconds = 2f;
        private const float DotSize = 12f;
        private const float RingSmall = 22f, RingLarge = 86f;
        private const float PulseSeconds = 1.1f;
        private const int PingFont = 14;
        private const float EdgeGap = 46f;        // how far inside the screen an off-screen ping is marked
        // -----------------------------------

        private const string InputName = "x2coop-chat";
        private const int TextureSize = 128;

        private static string _text = string.Empty;
        private static bool _focus;
        private static Texture2D _ring, _dot;
        private static GUIStyle _line, _input, _label;

        internal static void StartTyping() { _text = string.Empty; _focus = true; }

        internal static void Release()
        {
            if (_ring != null) { Object.Destroy(_ring); }
            if (_dot != null) { Object.Destroy(_dot); }
            _ring = _dot = null;
            _line = _input = _label = null;
            _text = string.Empty;
        }

        /// <summary>Runner.OnGUI, after the panel.</summary>
        internal static void Draw()
        {
            bool typing = SocialInput.Guard.Open;
            if (!typing && SocialLink.Chat.Lines.Count == 0 && SocialLink.Pings.Count == 0 && SocialLink.Peer < 0) { return; }
#if X2COOP_PROBES
            SocialProbe.NoteDraw();
#endif
            Styles();
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 oldMatrix = GUI.matrix;
            Color oldColour = GUI.color;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * oldMatrix;
            try
            {
                if (Event.current.type == EventType.Repaint) { DrawPings(scale); }
                DrawChat(scale, typing);
            }
            finally
            {
                GUI.matrix = oldMatrix;
                GUI.color = oldColour;
            }
        }

        private static Color ColourOf(bool host) { return host ? HostColour : GuestColour; }

        // ---- pings ----

        private static void DrawPings(float scale)
        {
            bool battle = SocialMap.Camera == null;
            Camera camera = battle ? SocialBattle.Camera : SocialMap.Camera;
            if (camera == null) { return; } // not looking at the map or a shared battle
            float height = Screen.height / scale;
            Rect area = camera.pixelRect; // the map can be smaller than the window
            area = new Rect(area.x / scale, height - area.yMax / scale, area.width / scale, area.height / scale);
            foreach (SocialLink.Ping p in SocialLink.Pings)
            {
                if (p.Battle != battle) { continue; }
                float age = Time.realtimeSinceStartup - p.At;
                float alpha = Mathf.Clamp01((SocialLink.PingSeconds - age) / FadeSeconds);
                Vector2 s = battle ? (Vector2)camera.WorldToScreenPoint(p.Place) : SocialMap.ToScreen(camera, p.X, p.Y);
                var at = new Vector2(s.x / scale, height - s.y / scale);
                string side = at.x < area.xMin ? " <" : at.x > area.xMax ? " >" : at.y < area.yMin ? " ^" : at.y > area.yMax ? " v" : string.Empty;
                bool visible = side.Length == 0;
                if (!visible)
                {
                    at = new Vector2(Mathf.Clamp(at.x, area.xMin + EdgeGap, area.xMax - EdgeGap), Mathf.Clamp(at.y, area.yMin + EdgeGap, area.yMax - EdgeGap));
                }
                Color c = ColourOf(p.FromHost);
                float pulse = age % PulseSeconds / PulseSeconds;
                Disc(_dot, at, DotSize + 4f, new Color(0f, 0f, 0f, 0.7f * alpha));
                Disc(_dot, at, DotSize, Fade(c, alpha));
                Disc(_ring, at, RingSmall, Fade(c, alpha));
                if (visible) { Disc(_ring, at, Mathf.Lerp(RingSmall, RingLarge, pulse), Fade(c, alpha * (1f - pulse))); }
                Caption(new Rect(at.x - 60f, at.y + RingSmall * 0.6f, 120f, 20f), (p.FromHost ? "Host" : "Guest") + side, c, alpha);
            }
            if (SocialInput.Aiming)
            {
                Vector2 m = Input.mousePosition;
                var at = new Vector2(m.x / scale, height - m.y / scale);
                Color c = ColourOf(SocialLink.IsHost);
                Disc(_ring, at, RingSmall * 1.4f, Fade(c, 0.9f));
                Caption(new Rect(at.x - 60f, at.y - 38f, 120f, 20f), "Click to ping", c, 0.9f);
            }
        }

        private static Color Fade(Color c, float alpha) { return new Color(c.r, c.g, c.b, c.a * alpha); }

        private static void Disc(Texture2D texture, Vector2 middle, float size, Color colour)
        {
            GUI.color = colour;
            GUI.DrawTexture(new Rect(middle.x - size / 2f, middle.y - size / 2f, size, size), texture);
        }

        private static void Caption(Rect r, string text, Color colour, float alpha)
        {
            GUI.color = new Color(0f, 0f, 0f, alpha);
            GUI.Label(new Rect(r.x + 1f, r.y + 1f, r.width, r.height), text, _label);
            GUI.color = Fade(colour, alpha);
            GUI.Label(r, text, _label);
        }

        // ---- chat ----

        private static void DrawChat(float scale, bool typing)
        {
            float bottom = Screen.height / scale - ChatBottom;
            if (typing) { TypingLine(new Rect(ChatLeft, bottom, ChatWidth, 26f)); }
            if (Event.current.type != EventType.Repaint) { return; }
            float now = Time.realtimeSinceStartup, y = bottom - 6f;
            List<ChatEntry> lines = SocialLink.Chat.Lines;
            int shown = 0;
            for (int i = lines.Count - 1; i >= 0 && shown < (typing ? LinesTyping : LinesShown); i--, shown++)
            {
                ChatEntry e = lines[i];
                float alpha = typing ? 1f : Mathf.Clamp01((LineSeconds - (now - e.At)) / FadeSeconds);
                if (alpha <= 0f) { break; } // older lines are gone as well
                var content = new GUIContent(e.Who == Speaker.Note ? e.Text : (e.Who == Speaker.Host ? "Host: " : "Guest: ") + e.Text);
                float h = _line.CalcHeight(content, ChatWidth);
                y -= h + 2f;
                var r = new Rect(ChatLeft, y, Mathf.Min(ChatWidth, Mathf.Ceil(_line.CalcSize(content).x)), h); // no wider than its words: other screens have panels here
                GUI.color = Fade(Backing, alpha);
                GUI.DrawTexture(r, Texture2D.whiteTexture);
                GUI.color = Fade(e.Who == Speaker.Note ? NoteColour : ColourOf(e.Who == Speaker.Host), alpha);
                GUI.Label(r, content, _line);
            }
            GUI.color = Color.white;
        }

        private static void TypingLine(Rect r)
        {
            Event e = Event.current;
            if (e.type == EventType.KeyDown)
            {
                if (e.keyCode == KeyCode.Escape) { e.Use(); StopTyping(); return; }
                if (!SocialInput.Guard.Armed && SocialInput.IsOpeningKey(e)) { e.Use(); }
                else if (SocialInput.IsEnter(e))
                {
                    e.Use();
                    string text = _text;
                    StopTyping();
                    SocialLink.Say(text);
                    return;
                }
                else if (e.keyCode == KeyCode.Tab || e.character == '\t') { e.Use(); }
            }
            GUI.color = Fade(Backing, 1.5f);
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.SetNextControlName(InputName);
            _text = GUI.TextField(r, _text, SocialRules.MaxChatChars, _input);
            if (_focus || GUI.GetNameOfFocusedControl() != InputName)
            {
                GUI.FocusControl(InputName);
                if (e.type == EventType.Repaint) { _focus = false; }
            }
            GUI.color = NoteColour;
            GUI.Label(new Rect(r.x, r.yMax + 1f, r.width, 20f),
                "Enter sends, Esc cancels   " + _text.Length + "/" + SocialRules.MaxChatChars, _line);
        }

        private static void StopTyping()
        {
            SocialInput.Guard.Stop();
            _text = string.Empty;
            GUIUtility.keyboardControl = 0;
        }

        // ---- styles and textures ----

        private static void Styles()
        {
            if (_line == null)
            {
                // richText off: a line must not be able to change its own size or colour.
                _line = new GUIStyle(GUI.skin.label) { fontSize = ChatFont, wordWrap = true, richText = false, padding = new RectOffset(6, 6, 2, 2), margin = new RectOffset() };
                _line.normal.textColor = Color.white;
                _label = new GUIStyle(GUI.skin.label) { fontSize = PingFont, fontStyle = FontStyle.Bold, alignment = TextAnchor.UpperCenter, richText = false };
                _label.normal.textColor = Color.white;
                _input = new GUIStyle(GUI.skin.textField) { fontSize = ChatFont, richText = false, alignment = TextAnchor.MiddleLeft };
            }
            if (_ring == null) { _ring = Shape(0.80f, 0.97f); }
            if (_dot == null) { _dot = Shape(-1f, 0.94f); }
        }

        /// <summary>A soft-edged white ring between two radii, 1 being the edge of the picture.</summary>
        private static Texture2D Shape(float inner, float outer)
        {
            var t = new Texture2D(TextureSize, TextureSize, TextureFormat.ARGB32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[TextureSize * TextureSize];
            float half = TextureSize / 2f, soft = half * 0.05f;
            for (int i = 0; i < pixels.Length; i++)
            {
                float dx = i % TextureSize + 0.5f - half, dy = i / TextureSize + 0.5f - half, d = Mathf.Sqrt(dx * dx + dy * dy);
                float a = Mathf.Clamp01((outer * half - d) / soft) * Mathf.Clamp01((d - inner * half) / soft);
                pixels[i] = new Color32(255, 255, 255, (byte)(a * 255f));
            }
            t.SetPixels32(pixels);
            t.Apply(false, true);
            return t;
        }
    }
}
