// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts.GroundCombat.Utils;

namespace X2Coop.Battle
{
    /// <summary>
    /// The guest's window for a soldier's pack, opened by the game's own pack button and key. The game's screen moves
    /// things on the PC it runs on; this one lists them and asks the host for one move at a time.
    /// </summary>
    internal static class BattlePackView
    {
        private const float Width = 640f, RefreshEvery = 0.25f;
        private const int WindowId = 0x58324350;

        internal struct Choice { internal string Place, Text; }
        internal struct Row { internal int Id; internal string Text; internal Choice[] Choices; }

        private static readonly Dictionary<string, List<Row>> Rows = new Dictionary<string, List<Row>>();
        private static bool _open;
        private static Entity _who, _selected;
        private static string _title = string.Empty;
        private static float _next, _height = 300f, _scale = 1f, _screen = 1080f;
        private static Rect _rect = new Rect(-1f, 0f, Width, 300f);
        private static Vector2 _scroll;
        private static GUIStyle _head, _text;

        internal static bool IsOpen { get { return _open; } }

        internal static bool UnderMouse
        {
            get
            {
                Vector3 m = Input.mousePosition;
                return _open && _rect.Contains(new Vector2(m.x, Screen.height - m.y) / _scale);
            }
        }

        internal static List<Row> In(string place)
        {
            List<Row> r;
            return Rows.TryGetValue(place, out r) ? r : new List<Row>();
        }

        internal static void Toggle(Entity soldier)
        {
            if (_open && Equals(_who, soldier)) { Close(); return; }
            _open = true;
            _who = soldier;
            _selected = Selected();
            _scroll = Vector2.zero;
            _next = 0f;
            Refresh();
            Log.Info("battle-pack: the guest opened the pack of " + _title);
        }

        internal static void Close() { _open = false; _who = _selected = null; Rows.Clear(); Cover(); }

        /// <summary>Every frame on the guest.</summary>
        internal static void Tick()
        {
            if (!_open) { return; }
            BattleSquadMsg s = BattleRequests.Squad;
            if (!BattleClicks.Commanding || s == null || !s.PlayersTurn) { Close(); return; }
            Entity now = Selected();
            if (now != null && !Equals(now, _selected)) { _selected = _who = now; _next = 0f; } // another soldier, their pack
            if (!BattleClicks.MayPack(_who)) { Close(); return; }
            if (Time.realtimeSinceStartup >= _next) { Refresh(); }
            Cover();
        }

        private static Entity Selected()
        {
            World w = SaveReceiver.MirrorWorld;
            Entity me = w == null ? null : BattleOrders.Player(w);
            return me != null && me.HasSelectedCombatant() ? me.SelectedCombatant().Value : null;
        }

        private static void Refresh()
        {
            _next = Time.realtimeSinceStartup + RefreshEvery;
            Rows.Clear();
            try
            {
                Entity heap = BattlePack.Heap(SaveReceiver.MirrorWorld, _who);
                _title = BattleOrders.Label(_who) + ": " + (int)_who.AvailableTU() + " time units to spend";
                foreach (string place in BattlePlaces.All)
                {
                    Rows[place] = BattlePack.In(place == BattlePlaces.Ground ? heap : _who, place).Select(i => Describe(i, place, heap)).ToList();
                }
            }
            catch (Exception ex) { Log.Exception("battle-pack list", ex); Close(); }
        }

        private static Row Describe(Entity item, string place, Entity heap)
        {
            Entity magazine = BattlePack.Magazine(item), counted = magazine ?? item;
            var choices = new List<Choice>();
            foreach (string to in BattlePlaces.From(place, magazine != null))
            {
                choices.Add(new Choice { Place = to, Text = BattleWords.Carry(to, BattlePack.Cost(_who, heap, item, to)) });
            }
            Entity gun = place == BattlePlaces.Ground ? null : BattlePack.WeaponFor(_who, item);
            if (gun != null) { choices.Add(new Choice { Place = BattlePlaces.Load, Text = BattleWords.Carry(BattlePlaces.Load, gun.ReloadCost().Value) }); }
            return new Row
            {
                Id = item.ID, Choices = choices.ToArray(),
                Text = BattleOrders.Label(item) + (counted.HasShots() ? "  " + (int)counted.Shots().Value + "/" + (int)counted.Shots().Maximum : string.Empty),
            };
        }

        /// <summary>A button in the window. The host checks everything again.</summary>
        internal static void Press(int item, string place)
        {
            World w = SaveReceiver.MirrorWorld;
            if (!_open || w == null || !w.EntityManager.IsAlive(item)) { return; }
            Entity it = w.EntityManager.GetEntity(item);
            if (place == BattlePlaces.Load) { BattleClicks.Load(_who, BattlePack.WeaponFor(_who, it), it); }
            else { BattleClicks.Carry(_who, it, place); }
            _next = 0f;
        }

        // ---- drawing ----

        /// <summary>Clicks on the window must not also send the soldier walking.</summary>
        private static void Cover()
        {
            Runtime.Runner r = Runtime.Runner.Instance;
            UI.PanelInputGuard.Cover(r != null ? r.transform : null, _open,
                new Rect(_rect.x * _scale, _rect.y * _scale, _rect.width * _scale, _rect.height * _scale), 1);
        }

        /// <summary>Runner.OnGUI.</summary>
        internal static void Draw()
        {
            if (!_open) { return; }
            _scale = Mathf.Max(1f, Screen.height / 1080f);
            float w = Screen.width / _scale, h = Screen.height / _scale;
            _screen = h;
            if (_rect.x < 0f && _rect.y == 0f) { _rect.x = (w - Width) * 0.5f; _rect.y = h * 0.2f; }
            _rect.width = Width;
            _rect.height = _height + 34f; // measured on the last repaint
            _rect.x = Mathf.Clamp(_rect.x, 0f, Mathf.Max(0f, w - Width));
            _rect.y = Mathf.Clamp(_rect.y, 1f, Mathf.Max(1f, h - 60f));
            Matrix4x4 old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1f)) * old;
            try
            {
                Styles();
                _rect = GUI.Window(WindowId, _rect, Body, string.Empty);
            }
            finally { GUI.matrix = old; }
        }

        private static void Styles()
        {
            if (_head != null) { return; }
            _head = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold, wordWrap = true };
            _text = new GUIStyle(GUI.skin.label) { fontSize = 14, wordWrap = true };
            _head.normal.textColor = _text.normal.textColor = Color.white;
        }

        private static void Body(int id)
        {
            int item;
            bool close;
            string place = Contents(out item, out close);
            GUI.DragWindow(new Rect(0f, 0f, _rect.width - 80f, 24f));
            // Last: both empty the list this window was drawn from.
            if (place != null) { Press(item, place); }
            if (close) { Close(); }
        }

        /// <summary>Everything in the window. Returns where to move the item whose button was pressed, or null.</summary>
        private static string Contents(out int item, out bool close)
        {
            Color colour = GUI.color;
            GUI.color = new Color(0.07f, 0.09f, 0.12f, 0.96f);
            GUI.DrawTexture(new Rect(1f, 1f, _rect.width - 2f, _rect.height - 2f), Texture2D.whiteTexture);
            GUI.color = colour;
            GUILayout.BeginVertical();
            GUILayout.BeginHorizontal();
            GUILayout.Label(_title, _head);
            GUILayout.FlexibleSpace();
            close = GUILayout.Button("Close", GUILayout.Width(70f));
            GUILayout.EndHorizontal();

            item = 0;
            string to = null;
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && !BattleRequests.Waiting && BattleClicks.Queued == 0;
            int lines = BattlePlaces.All.Sum(p => 1 + Math.Max(1, In(p).Count));
            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(UI.PanelLayout.PackList(lines, _screen)));
            foreach (string place in BattlePlaces.All)
            {
                GUILayout.Label(BattleWords.Place(place), _head);
                List<Row> rows = In(place);
                if (rows.Count == 0) { GUILayout.Label("   nothing", _text); }
                foreach (Row row in rows)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("   " + row.Text, _text);
                    GUILayout.FlexibleSpace();
                    foreach (Choice c in row.Choices)
                    {
                        if (GUILayout.Button(c.Text, GUILayout.MinWidth(62f))) { item = row.Id; to = c.Place; }
                    }
                    GUILayout.EndHorizontal();
                }
            }
            GUILayout.EndScrollView();
            GUI.enabled = enabled;
            GUILayout.Label("The number on a button is what the move costs in time units.", _text);
            GUILayout.Label(BattleClicks.Line ?? string.Empty, _text);
            GUILayout.EndVertical();
            if (UnityEngine.Event.current.type == EventType.Repaint) { _height = GUILayoutUtility.GetLastRect().height; }
            return to;
        }

#if X2COOP_PROBES
        /// <summary>Fills the window with this many made-up things on the ground, draws it by hand and says where it would end on a screen this high.</summary>
        internal static float ProbeEnd(int things, float screen, Action<Action> pass)
        {
            float was = _screen, height = _height;
            Rows.Clear();
            Rows[BattlePlaces.Ground] = Enumerable.Range(1, things).Select(n => new Row
            {
                Id = -n, Text = "Test thing " + n, Choices = new[] { new Choice { Place = BattlePlaces.Hand, Text = "Hand 4" }, new Choice { Place = BattlePlaces.Pack, Text = "Backpack 8" } },
            }).ToList();
            _screen = screen;
            _title = "Test soldier: 60 time units to spend";
            pass(() =>
            {
                Styles();
                GUILayout.BeginArea(new Rect(0f, 0f, Width, 2000f), GUIContent.none, GUI.skin.window);
                int item;
                bool close;
                Contents(out item, out close);
                GUILayout.EndArea();
            });
            float end = screen * 0.2f + _height + 34f;
            Rows.Clear();
            _screen = was;
            _height = height;
            return end;
        }
#endif
    }
}
