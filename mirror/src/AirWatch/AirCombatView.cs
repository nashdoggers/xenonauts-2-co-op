using UnityEngine;
using X2Coop.Net;
using X2Coop.Runtime;

namespace X2Coop.AirWatch
{
    /// <summary>The guest's radar view of the host's air combat. Watching only: it sends nothing.</summary>
    internal static class AirCombatView
    {
        private const float Size = 520f, Head = 26f;
        private static readonly Color Ours = new Color(0.45f, 0.8f, 1f), Theirs = new Color(1f, 0.45f, 0.35f);
        private static GUIStyle _label;
        private static float _x, _z, _half;
        private static bool _placed;

        /// <summary>Called from OnGUI inside the panel's 1080p layout.</summary>
        internal static void Draw(Runner runner, float scale)
        {
            AirPicture pic = AirCombatLink.GuestPicture(runner);
            if (pic == null || pic.Frames == 0) { _placed = false; return; }
            if (Event.current.type != EventType.Repaint) { return; }
            if (_label == null) { _label = new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.UpperCenter, wordWrap = false }; }
            pic.Step(Time.realtimeSinceStartup);
            float x, z, half;
            if (pic.Bounds(out x, out z, out half))
            {
                // Follow slowly, so the picture does not jump when an aircraft drops out.
                float k = _placed ? Mathf.Clamp01(Time.unscaledDeltaTime * 3f) : 1f;
                _x = Mathf.Lerp(_x, x, k);
                _z = Mathf.Lerp(_z, z, k);
                _half = Mathf.Lerp(_half, half, k);
                _placed = true;
            }
            if (!_placed) { return; }

            var box = new Rect((Screen.width / scale - Size) * 0.5f, 130f, Size, Size + Head);
            Fill(box, new Color(0.02f, 0.05f, 0.09f, 0.94f));
            _label.normal.textColor = Color.white;
            GUI.Label(new Rect(box.x, box.y + 4f, Size, 20f), pic.Speed == 0 ? "Air combat, watching the host (paused)" : "Air combat, watching the host", _label);
            var map = new Rect(box.x, box.y + Head, Size, Size);
            for (int i = 1; i < 8; i++)
            {
                Fill(new Rect(map.x + Size * i / 8f, map.y, 1f, Size), new Color(0.3f, 0.6f, 0.7f, 0.15f));
                Fill(new Rect(map.x, map.y + Size * i / 8f, Size, 1f), new Color(0.3f, 0.6f, 0.7f, 0.15f));
            }
            foreach (AirShotFrame s in pic.Shots)
            {
                Vector2 at = Place(map, s.X / AirCombatFrameMsg.Scale, s.Z / AirCombatFrameMsg.Scale);
                if (map.Contains(at)) { Fill(new Rect(at.x - 1.5f, at.y - 1.5f, 3f, 3f), s.Alien ? Theirs : Color.yellow); }
            }
            foreach (AirPicture.Plane p in pic.Planes)
            {
                if (!p.Known) { continue; }
                Vector2 at = Place(map, p.X, p.Z);
                at.x = Mathf.Clamp(at.x, map.x + 10f, map.xMax - 10f);
                at.y = Mathf.Clamp(at.y, map.y + 10f, map.yMax - 40f);
                bool flying = p.State == AirUnitState.Flying;
                Color c = flying ? (p.Alien ? Theirs : Ours) : Color.gray;
                if (flying) { Arrow(at, p.Heading, c); }
                _label.normal.textColor = c;
                GUI.Label(new Rect(at.x - 80f, at.y + 12f, 160f, 18f), flying ? p.Name
                    : p.Name + (p.State == AirUnitState.Retreated ? " (left)" : " (down)"), _label);
                if (!flying || p.MaxHitPoints <= 0) { continue; }
                Fill(new Rect(at.x - 20f, at.y + 30f, 40f, 4f), new Color(0f, 0f, 0f, 0.7f));
                Fill(new Rect(at.x - 20f, at.y + 30f, 40f * Mathf.Clamp01((float)p.HitPoints / p.MaxHitPoints), 4f), c);
            }
        }

        private static Vector2 Place(Rect map, float x, float z)
        {
            return new Vector2(map.center.x + (x - _x) / _half * Size * 0.5f, map.center.y - (z - _z) / _half * Size * 0.5f);
        }

        private static void Arrow(Vector2 at, float heading, Color c)
        {
            Matrix4x4 old = GUI.matrix;
            // Rotate in layout space: the 1080p scale stays outermost.
            GUI.matrix = old * Matrix4x4.TRS(at, Quaternion.Euler(0f, 0f, heading), Vector3.one);
            for (int i = 0; i < 9; i++) { Fill(new Rect(-i * 0.75f, -9f + i * 2f, i * 1.5f + 1f, 2f), c); }
            GUI.matrix = old;
        }

        private static void Fill(Rect r, Color c)
        {
            Color old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }
    }
}
