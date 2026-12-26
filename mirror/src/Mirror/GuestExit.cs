using System;
using System.Diagnostics;
using UnityEngine;
using Xenonauts;
using X2Coop.Session;

namespace X2Coop.Mirror
{
    /// <summary>Why a guest session ended, in the words the guest should see.</summary>
    public enum ExitReason : byte
    {
        Lost = 0,      // timeout, or the host's game went away
        HostEnded = 1,
        Left = 2,      // the guest pressed Stop
        CampaignOver = 3, // won or lost, and the guest is done looking
    }

    /// <summary>
    /// What happens to the guest when a session ends. The campaign on screen is a copy of the
    /// HOST's, under the host's campaign name: played on, its autosaves and quicksaves would
    /// land in (and rotate out) the guest's own saves of that name. So it is never handed over.
    ///
    ///   session ends -> MirrorMode.Ended: clock held, firewall as it was, every save, load and
    ///   new-game path still blocked, the guest is told why
    ///   -> after a short hold, the game's own "quit to main menu" screen change
    ///   -> menu reached and the copy disposed: MirrorMode.Off, files deleted, all paths open
    ///
    /// A new save offer inside the hold (a rejoin) takes over from Ended by itself.
    /// </summary>
    public static class GuestExit
    {
        private const int LostHoldMs = 20000;     // time for a rejoin before the view is dropped
        private const int HostEndedHoldMs = 6000; // time to read the message
        private const int EndingHoldMs = 60000;   // and the end of the campaign
        private const int RetryMs = 5000;         // the game refuses a screen change during another
        private const int NoticeMs = 15000;

        private static readonly Stopwatch Held = new Stopwatch();
        private static readonly Stopwatch Asked = new Stopwatch();
        private static readonly Stopwatch NoticeAge = new Stopwatch();
        private static ExitReason _reason;
        private static string _ending; // the host left while the guest was looking at how the campaign ended
        private static string _notice;
        private static GUIStyle _style;

        /// <summary>Called by SessionClient just before it resets a session that was running.</summary>
        internal static void NoteReason(ExitReason reason)
        {
            if (MirrorState.Mode == MirrorMode.Ended) { return; } // a failed rejoin changes nothing
            _reason = reason;
            _ending = reason == ExitReason.HostEnded ? PopupLink.Ending : null;
            Notice(Why() + " Your own saves have not been changed.");
        }

        /// <summary>SaveReceiver.Reset: the host's campaign is still on screen, or still loading.</summary>
        internal static void Begin()
        {
            Held.Restart();
            Asked.Reset();
            Log.Info("guest exit: " + _reason + ", the host's campaign is still open - saving stays off, "
                + "main menu in " + HoldMs + "ms");
        }

        private static int HoldMs
        {
            get
            {
                int def = _reason == ExitReason.Left || _reason == ExitReason.CampaignOver ? 0
                    : _ending != null ? EndingHoldMs : _reason == ExitReason.HostEnded ? HostEndedHoldMs : LostHoldMs;
                return DebugSettings.GetInt("exitHoldMs", def);
            }
        }

        /// <summary>Per frame, from SaveReceiver.Tick.</summary>
        internal static void Tick()
        {
            if (MirrorState.Mode != MirrorMode.Ended) { return; }
            var main = XenonautsMain.Instance;
            var sm = main != null ? main.ScreenManager : null;
            if (sm == null || sm.IsTransitioning) { return; } // booting, or a load that has to land first
            if (!SaveReceiver.HostCopyOpen())
            {
                Held.Reset();
                Asked.Reset();
                SaveReceiver.ReleaseCopy();
                Log.Info("guest exit: host's campaign closed (screen=" + sm.CurrentScreen
                    + ") - saving and loading allowed again");
                Notice(Why() + " Your own saves have not been changed.");
                return;
            }
            if (Asked.IsRunning)
            {
                if (Asked.ElapsedMilliseconds < RetryMs) { return; }
                Log.Warn("guest exit: still on " + sm.CurrentScreen + ", asking again");
            }
            else if (Held.ElapsedMilliseconds < HoldMs) { return; }
            ToMenu(sm);
        }

        private static void ToMenu(Common.Screens.ScreenManager<GameScreens> sm)
        {
            Asked.Restart();
            // The same call as Quit > Main menu in the pause menu.
            bool ok = sm.RequestMoveTo(GameScreens.MainMenu, null, true);
            Log.Info("guest exit: main menu requested, accepted=" + ok);
        }

        /// <summary>
        /// Every join passes here (SessionClient.SendHello). The host's campaign replaces whatever
        /// is open without saving it, so a guest's own running campaign must be left first.
        /// </summary>
        internal static bool MayJoin()
        {
            NoticeAge.Reset(); // the last session's message
            if (MirrorState.Mode != MirrorMode.Off) { return true; }
            var main = XenonautsMain.Instance;
            var sm = main != null ? main.ScreenManager : null;
            if (ScreenGuard.StrategyWorld == null
                && (sm == null || sm.CurrentScreen != GameScreens.GroundCombat)) { return true; }
            Log.Warn("guest exit: join refused, the guest's own campaign is open");
            Notice(OwnCampaignText);
            return false;
        }

        internal const string OwnCampaignText = "Save your campaign and go to the main menu before you join. "
            + "Joining opens the host's campaign over it.";

        /// <summary>A save, load, delete or new-game action of the player was refused.</summary>
        internal static void NoteBlocked()
        {
            Notice(SaveReceiver.HostCopyOpen() // on the map or in a battle
                ? "This is the host's campaign. Saving and loading are off here."
                : "You are still in a co-op session. Press F6, then " + UI.CoopPanel.StopLabel + ", to play your own campaign.");
        }

        internal static void Notice(string text)
        {
            _notice = text;
            NoticeAge.Restart();
        }

        /// <summary>The text on screen now, or null. Read by Draw and by the probes.</summary>
        internal static string Text
        {
            get
            {
                if (MirrorState.Mode == MirrorMode.Ended)
                {
                    long left = (HoldMs - Held.ElapsedMilliseconds + 999) / 1000;
                    return Why() + " This is the host's campaign, so it cannot be saved or played on here. "
                        + "Your own saves have not been changed.\n"
                        + (left > 0 && !Asked.IsRunning ? "Main menu in " + left + " s"
                            : "Going to the main menu...");
                }
                if (NoticeAge.IsRunning && NoticeAge.ElapsedMilliseconds < NoticeMs) { return _notice; }
                return null;
            }
        }

        private static string Why()
        {
            return _ending != null ? _ending + " The host has left, and the co-op session is over."
                : _reason == ExitReason.HostEnded ? "The host ended the co-op session."
                : _reason == ExitReason.Left ? "You left the co-op session."
                : _reason == ExitReason.CampaignOver ? "The host's campaign is over, and so is the co-op session."
                : "The connection to the host was lost.";
        }

        /// <summary>Runner.OnGUI: the message, below the co-op banner, the pause line and the hint.</summary>
        internal static void Draw()
        {
            string text = Text;
            if (text == null) { return; }
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            Matrix4x4 old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * old;
            try { DrawAt(text, Screen.width / scale); }
            finally { GUI.matrix = old; }
        }

        /// <summary>screen is its width in 1080p units.</summary>
        internal static void DrawAt(string text, float screen)
        {
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 16, wordWrap = true, alignment = TextAnchor.MiddleCenter,
                    padding = new RectOffset(16, 16, 10, 10),
                };
                _style.normal.textColor = Color.white;
            }
            Rect r = UI.CoopPanel.MessageRect(620f, screen,
                UI.PanelLayout.Top + 2f + Orders.TimeLink.OverlayHeight + UI.GuestHintView.Room);
            r.height = _style.CalcHeight(new GUIContent(text), r.width);
#if X2COOP_PROBES
            Probes.PanelFixProbe.NoticeAt = r;
#endif
            GUI.Box(r, text, _style);
            bool ended = MirrorState.Mode == MirrorMode.Ended;
            if (!GUI.Button(new Rect(r.xMax - 150, r.yMax + 4, 150, 28), ended ? "Main menu now" : "OK")) { return; }
            if (!ended) { NoticeAge.Reset(); return; }
            var sm = XenonautsMain.Instance != null ? XenonautsMain.Instance.ScreenManager : null;
            if (sm != null && !sm.IsTransitioning) { ToMenu(sm); }
        }

        internal static void Reset()
        {
            Held.Reset();
            Asked.Reset();
            NoticeAge.Reset();
        }
    }
}
