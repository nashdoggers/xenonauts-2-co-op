// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using UnityEngine;

namespace X2Coop.UI
{
    /// <summary>
    /// Draws one line under the co-op banner, and under the pause line while there is one: why a click did
    /// nothing, or what the host is being asked; for the host, about the friend's base. Sits on the Runner's
    /// object, so it goes away with it.
    /// </summary>
    internal sealed class GuestHintView : MonoBehaviour
    {
        private const float OneLine = 30f;
        private static float _height = OneLine; // as last drawn: a long text takes more than one line on a small screen
        private GUIStyle _style;

        /// <summary>What to say now, or null.</summary>
        internal static string Line
        {
            get { return Mirror.MirrorState.Mode == Mirror.MirrorMode.Off ? Orders.SecondBase.Line : Mirror.GuestScreens.Text; }
        }

        /// <summary>The height the line takes now, so that a notice starts below it.</summary>
        internal static float Room { get { return PanelLayout.Room(Line != null ? _height : 0f); } }

        internal static void Ensure()
        {
            Runtime.Runner runner = Runtime.Runner.Instance;
            if (runner != null && runner.GetComponent<GuestHintView>() == null) { runner.gameObject.AddComponent<GuestHintView>(); }
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint) { return; }
#if X2COOP_PROBES
            if (Probes.PictureProbe.Bare) { return; }
#endif
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * old;
            try { DrawAt(Screen.width / scale); }
            finally { GUI.matrix = old; }
        }

        /// <summary>screen is its width in 1080p units.</summary>
        internal void DrawAt(float screen)
        {
            string text = Line;
            if (text == null) { return; }
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.box) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = true };
                _style.normal.textColor = new Color(1f, 0.9f, 0.6f);
            }
            var content = new GUIContent(text);
            Rect r = CoopPanel.MessageRect(Mathf.Max(300f, _style.CalcSize(content).x + 24f), screen,
                PanelLayout.Top + Orders.TimeLink.OverlayHeight);
            r.height = _height = Mathf.Max(OneLine, _style.CalcHeight(content, r.width));
            _style.Draw(r, content, false, false, false, false);
#if X2COOP_PROBES
            Probes.PanelFixProbe.HintAt = r;
#endif
        }
    }
}
