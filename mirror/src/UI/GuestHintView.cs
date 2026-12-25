// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using UnityEngine;

namespace X2Coop.UI
{
    /// <summary>
    /// Draws one line under the co-op banner: why a click did nothing, or what the host is
    /// being asked; for the host, about the friend's base. Sits on the Runner's object, so it goes away with it.
    /// </summary>
    internal sealed class GuestHintView : MonoBehaviour
    {
        private GUIStyle _style;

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
            string text = Mirror.MirrorState.Mode == Mirror.MirrorMode.Off ? Orders.SecondBase.Line : Mirror.GuestScreens.Text;
            if (text == null) { return; }
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.box) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                _style.normal.textColor = new Color(1f, 0.9f, 0.6f);
            }
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * old;
            float w = Mathf.Max(300f, _style.CalcSize(new GUIContent(text)).x + 24f);
            _style.Draw(new Rect((Screen.width / scale - w) * 0.5f, 126, w, 30), new GUIContent(text), false, false, false, false);
            GUI.matrix = old;
        }
    }
}
