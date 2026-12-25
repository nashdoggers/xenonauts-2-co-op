// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System.Collections.Generic;
using System.Linq;
using Artitas;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.Strategy.Utils;

namespace X2Coop.Orders
{
    /// <summary>
    /// Guest side of AircraftLink: keeps the host's list, sends one order at a time and draws
    /// the panel section. AircraftButtons.cs sends the same orders from the game's own windows.
    /// Nothing here touches the guest's own world.
    /// </summary>
    internal static class AircraftGuest
    {
        private const float AnswerWait = 5f;

        internal static AircraftViewMsg View { get; private set; }
        internal static string Text { get; private set; }

        private static AircraftOrderMsg _pending;
        private static float _pendingUntil;
        private static bool _repeated;
        private static Vector2? _place; // clicked with the map's launch button, waits for aircraft
        private static long _used; // highest order number the host has used up
        private static readonly HashSet<int> Chosen = new HashSet<int>();

        internal static bool Waiting { get { return _pending != null; } }

#if X2COOP_PROBES
        internal static AircraftOrderMsg LastAsked;
        internal static AircraftAnswer LastAnswer;
#endif

        internal static void Reset()
        {
            View = null;
            Text = null;
            _pending = null;
            _place = null;
            MapPick.Stop();
            _used = 0;
            Chosen.Clear();
        }

        internal static void OnView(AircraftViewMsg v)
        {
            if (View != null && View.Epoch == v.Epoch && v.Revision < View.Revision) { return; }
            if (View == null || View.Epoch != v.Epoch) { Reset(); }
            View = v;
            if (v.LastSequence > _used) { _used = v.LastSequence; }
            Chosen.RemoveWhere(k => !v.Items.Any(i => i.Key == k && i.CanOrder));
            if (!v.Open) { Text = null; _place = null; MapPick.Stop(); }
        }

        internal static void OnReceipt(AircraftReceiptMsg r)
        {
            if (_pending == null || r.Epoch != _pending.Epoch || r.Sequence != _pending.Sequence) { return; }
            _pending = null;
#if X2COOP_PROBES
            LastAnswer = r.Answer;
#endif
            if (r.LastSequence > _used) { _used = r.LastSequence; }
            switch (r.Answer)
            {
                case AircraftAnswer.Applied: Text = "Done."; Chosen.Clear(); break;
                case AircraftAnswer.AskedHost: Text = "The host is asked to confirm."; Chosen.Clear(); break;
                case AircraftAnswer.Refused: Text = r.Text.Length > 0 ? "Not possible: " + r.Text : "Not possible."; break;
                case AircraftAnswer.Changed: Text = "Things have changed. Look at the list and try again."; break;
                case AircraftAnswer.Busy: Text = "The host is busy with another window. Try again soon."; break;
                case AircraftAnswer.Closed: Text = "The host does not allow aircraft orders."; break;
                default: Text = "The host's game did not carry it out. Try again."; break;
            }
            Mirror.GuestScreens.Tell(Text); // the order may come from a button of the game, with F6 closed
            Log.Info("aircraft: answer " + r.Answer + " seq=" + r.Sequence + (r.Text.Length > 0 ? " (" + r.Text + ")" : string.Empty));
        }

        /// <summary>Why the host cannot be asked right now, or null.</summary>
        internal static string Blocked
        {
            get
            {
                if (Session.SessionClient.HostBusy) { return Session.SessionClient.HostBusyText; }
                if (AircraftLink.Runner == null || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { return "The map is not live right now. Try again in a moment."; }
                if (View == null) { return "No word on aircraft from the host yet. The host can allow your orders in F6, under Aircraft."; }
                if (!View.Open) { return "The host does not allow aircraft orders. The host can allow them in F6, under Aircraft."; }
                return Waiting ? "Wait for the last order" : null;
            }
        }

        /// <summary>The host's key for something on the guest's map, or 0. By entity: two squadrons may have one name.</summary>
        internal static int KeyOf(Entity e) { return Find(e).Key; }

        /// <summary>The same, but only for what aircraft can be sent to.</summary>
        internal static int TargetKey(Entity e)
        {
            AircraftItem i = Find(e);
            return i.Kind == AircraftKind.Ufo || i.Kind == AircraftKind.Site ? i.Key : 0;
        }

        private static AircraftItem Find(Entity e)
        {
            int id = View == null || e == null || !e.IsAlive() ? -1 : Replication.StateApplier.Map.HostIdLive(e.ID);
            return id < 0 ? default(AircraftItem) : View.Items.FirstOrDefault(i => i.Id == id);
        }

        /// <summary>A mission has several steps; this is the one the host lists, as the guest has it, or null.</summary>
        internal static Entity SiteOf(Entity step)
        {
            if (step == null || !step.IsAlive() || !step.HasActivityController()) { return null; }
            if (TargetKey(step) != 0) { return step; }
            Entity mission = step.ActivityController().Value;
            foreach (AircraftItem i in View.Items)
            {
                int id = i.Kind == AircraftKind.Site ? Replication.StateApplier.Map.GuestIdLive(i.Id) : -1;
                Entity e = id >= 0 ? step.World.EntityManager.GetEntity(id) : null;
                if (e != null && e.IsAlive() && e.HasActivityController() && ReferenceEquals(e.ActivityController().Value, mission)) { return e; }
            }
            return null;
        }

        /// <summary>Null when the order is on its way, else what to tell the player.</summary>
        internal static string Ask(AircraftAction action, int[] units, int target, Vector2 point)
        {
            return Order(action, units, target, point) ? null : Blocked ?? "The host did not get the order. Try again.";
        }

        /// <summary>The game's launch window needs a target, and a place is none, so F6 asks which aircraft go there.</summary>
        internal static void ChooseFor(Vector2 place)
        {
            _place = place;
            Text = null;
            UI.CoopPanel.Show("Aircraft");
        }

        /// <summary>Asks the host. Target 0 = the map point.</summary>
        internal static bool Order(AircraftAction action, int[] units, int target, Vector2 point)
        {
            Runtime.Runner runner = AircraftLink.Runner;
            AircraftViewMsg v = View;
            if (Session.SessionClient.HostBusy) { Text = Session.SessionClient.HostBusyText; return false; }
            if (v == null || !v.Open || Waiting || units.Length == 0 || runner == null
                || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { return false; }
            var m = new AircraftOrderMsg
            {
                SessionId = runner.SessionId, Epoch = v.Epoch, Sequence = _used + 1, Revision = v.Revision, Action = action,
                Units = units, Target = target, X = Mathf.RoundToInt(point.x * 1000f), Y = Mathf.RoundToInt(point.y * 1000f),
            };
            if (!AircraftLink.Send(runner.Transport.ServerPeerId, m)) { return false; }
            _pending = m;
#if X2COOP_PROBES
            LastAsked = m;
#endif
            _pendingUntil = Time.realtimeSinceStartup + AnswerWait;
            _repeated = false;
            Text = "Asking the host...";
            Mirror.GuestScreens.Tell(Text);
            Log.Info("aircraft: asked " + action + " seq=" + m.Sequence + " units=" + units.Length + " target=" + target);
            return true;
        }

        internal static void Tick(float now)
        {
            Runtime.Runner runner = AircraftLink.Runner;
            if (View != null && (runner == null || runner.SessionId != View.SessionId)) { Reset(); return; }
            if (_pending != null && now > _pendingUntil)
            {
                // The host answers a repeat with its first answer, so asking twice cannot act twice.
                if (!_repeated && AircraftLink.Send(runner.Transport.ServerPeerId, _pending))
                {
                    _repeated = true;
                    _pendingUntil = now + AnswerWait;
                }
                else { _pending = null; Text = "No answer from the host."; Mirror.GuestScreens.Tell(Text); }
            }
            MapPick.Tick(now);
            AircraftButtons.Tick();
        }

        private static void SendTo(int target, Vector2 point)
        {
            AircraftViewMsg v = View;
            if (v == null || Chosen.Count == 0) { return; }
            bool squadron = v.Items.Any(i => i.Kind == AircraftKind.Squadron && Chosen.Contains(i.Key));
            if (Order(squadron ? AircraftAction.Redirect : AircraftAction.Launch, Chosen.ToArray(), target, point)) { _place = null; }
        }

        // ------------------------------------------------------------------
        // panel
        // ------------------------------------------------------------------

        private static bool IsHost
        {
            get
            {
                Runtime.Runner r = AircraftLink.Runner;
                return r != null && r.Transport != null && r.Transport.CurrentRole == NetTransport.Role.Host;
            }
        }

        internal static bool PanelVisible() { return IsHost || (View != null && View.Open); }

        internal static void DrawPanel()
        {
            if (IsHost)
            {
                bool on = GUILayout.Toggle(AircraftLink.HostAllows, " Let the guest launch and direct aircraft");
                if (on != AircraftLink.HostAllows) { AircraftLink.Allow(on); }
                GUILayout.Label(AircraftLink.HostText ?? "You can always call a squadron home. The guest cannot undo that.");
                bool watch = GUILayout.Toggle(AirWatch.AirCombatLink.HostAllows, " Let the guest watch air combat");
                if (watch != AirWatch.AirCombatLink.HostAllows) { AirWatch.AirCombatLink.Allow(watch); }
                GUILayout.Label(watch ? "The guest sees your fight as a radar picture and cannot touch anything."
                    : "Off: the guest only reads that you are in a fight.");
                return;
            }
            AircraftViewMsg v = View;
            if (v == null) { return; }
            GUILayout.Label(MapPick.Line ?? Text ?? (_place != null ? "Choose the aircraft for the place you clicked."
                : "Choose aircraft or one squadron, then where to send them."));
            bool free = !Waiting && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active;
            foreach (AircraftItem i in v.Items)
            {
                if (i.Kind != AircraftKind.Aircraft && i.Kind != AircraftKind.Squadron) { continue; }
                GUILayout.BeginHorizontal();
                GUI.enabled = free && i.CanOrder;
                bool was = Chosen.Contains(i.Key);
                bool now = GUILayout.Toggle(was, " " + i.Name + ": " + i.Status);
                if (now != was) { Choose(v, i, now); }
                if (i.Kind == AircraftKind.Squadron && GUILayout.Button("Return", GUILayout.Width(70)))
                {
                    Order(AircraftAction.Return, new[] { i.Key }, 0, Vector2.zero);
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
            GUI.enabled = free && Chosen.Count > 0;
            if (_place != null && GUILayout.Button("Send to the place you clicked")) { SendTo(0, _place.Value); }
            foreach (AircraftItem i in v.Items)
            {
                if (i.Kind != AircraftKind.Ufo && i.Kind != AircraftKind.Site) { continue; }
                if (GUILayout.Button("Send to " + i.Name)) { SendTo(i.Key, Vector2.zero); }
            }
            if (GUILayout.Button(MapPick.Active ? "Cancel" : "Send to a place I click on the map"))
            {
                if (MapPick.Active) { MapPick.Stop(); } else { MapPick.Start((t, p) => SendTo(TargetKey(t), p)); }
            }
            GUI.enabled = true;
        }

        // Aircraft go together; a squadron is ordered on its own.
        private static void Choose(AircraftViewMsg v, AircraftItem item, bool on)
        {
            if (!on) { Chosen.Remove(item.Key); return; }
            Chosen.RemoveWhere(k => item.Kind == AircraftKind.Squadron || v.Items.Any(i => i.Key == k && i.Kind == AircraftKind.Squadron));
            Chosen.Add(item.Key);
        }
    }
}
