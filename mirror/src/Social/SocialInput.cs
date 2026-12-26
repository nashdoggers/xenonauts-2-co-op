using System;
using System.Reflection;
using Artitas;
using Common.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Session;
using Xenonauts.Strategy.Systems;
using Event = UnityEngine.Event;

namespace X2Coop.Social
{
    /// <summary>
    /// Keys. Read from XenonautsInputMappings in 7.29.0: the game binds no G and no T anywhere. Enter only
    /// accepts dialogs on the map, but ends the turn in a battle, so chat opens with T there.
    ///
    /// While a line is being typed the game must not see the keys. InputSystem already stops sending key
    /// events when IsFocusedOnUIInputField says a text box is in use, so that answer becomes true for us
    /// too. The few places that read keys directly get the same treatment. The click that places a ping
    /// is hidden from the game's buttons and icons in the same way.
    /// </summary>
    internal static class SocialInput
    {
        private const KeyCode BattleChatKey = KeyCode.T;

        internal static readonly TypingGuard Guard = new TypingGuard();

        /// <summary>Hold and click the map. -x2coop.pingKey=V picks another for a player who bound G.</summary>
        internal static readonly KeyCode PingKey = ReadPingKey();

        private static MethodInfo _gameTyping;
        private static int _clickFrame = -1;
        private static bool _ourClick, _openedWithLetter;
        private static int _enterTaken = -10; // the last frame in which Enter belonged to the game

        /// <summary>True while the game must not see keys or this click.</summary>
        internal static bool Blocking { get { return Guard.Blocking || OurClick; } }

        private static KeyCode ReadPingKey()
        {
            KeyCode k;
            string s = DebugSettings.Get("pingKey");
            return s != null && Enum.TryParse(s, true, out k) && k != KeyCode.None ? k : KeyCode.G;
        }

        internal static void Apply(Harmony patcher)
        {
            if (patcher == null || !SocialLink.Enabled) { return; }
            _gameTyping = AccessTools.Method(typeof(Common.Input.InputSystem), "IsFocusedOnUIInputField");
            Patch(patcher, _gameTyping, null, nameof(AlsoTyping));
            Patch(patcher, AccessTools.Method(typeof(Common.Input.XenonautsInputMapExtensions), "NativeTestAction"), nameof(NoKey), null);
            // By name: these types come from UnityEngine.UI, which the build does not reference.
            Patch(patcher, AccessTools.Method("Common.Code.Input.GameStandaloneInputModule:Process"), nameof(NoClick), null);
            Patch(patcher, AccessTools.Method("UnityEngine.EventSystems.StandaloneInputModule:SendMoveEventToSelectedObject"), nameof(NoKey), null);
            Patch(patcher, AccessTools.Method("UnityEngine.EventSystems.StandaloneInputModule:SendSubmitEventToSelectedObject"), nameof(NoKey), null);
            foreach (string way in new[] { "Up", "Down", "Left", "Right" })
            {
                Patch(patcher, AccessTools.Method("Com.LuisPedroFonseca.ProCamera2D.ProCamera2DPanAndZoom:IsCameraPan" + way), nameof(NoKey), null);
            }
        }

        private static void Patch(Harmony patcher, MethodInfo target, string prefix, string postfix)
        {
            try
            {
                if (target == null) { Log.Warn("social: input method not found, " + (prefix ?? postfix)); return; }
                patcher.Patch(target, prefix != null ? new HarmonyMethod(typeof(SocialInput), prefix) : null,
                    postfix != null ? new HarmonyMethod(typeof(SocialInput), postfix) : null);
                Log.Info("social: patch-applied " + target.DeclaringType.Name + "." + target.Name);
            }
            catch (Exception ex) { Log.Exception("social patch " + target.Name, ex); }
        }

        private static void AlsoTyping(ref bool __result) { __result |= Blocking; }

        private static bool NoKey(ref bool __result)
        {
            if (!Blocking) { return true; }
            __result = false;
            return false;
        }

        private static bool NoClick() { return !OurClick; }

        /// <summary>True from the press to the release of a ping click. Asked by patches in any order, so worked out once per frame.</summary>
        private static bool OurClick
        {
            get
            {
                if (_clickFrame == Time.frameCount) { return _ourClick; }
                _clickFrame = Time.frameCount;
                if (Input.GetMouseButtonDown(0)) { _ourClick = Input.GetKey(PingKey) && CanPing; }
                else if (_ourClick && !Input.GetMouseButton(0) && !Input.GetMouseButtonUp(0)) { _ourClick = false; }
                return _ourClick;
            }
        }

        private static bool CanPing
        {
            get { return !Guard.Open && SocialLink.Peer >= 0 && (SocialMap.Camera != null || SocialBattle.Camera != null) && !GameTyping(); }
        }

        /// <summary>The ping key is held and a click would place a ping.</summary>
        internal static bool Aiming { get { return Input.GetKey(PingKey) && CanPing; } }

        private static bool GameTyping()
        {
            // Our own postfix answers too, but only while Guard.Blocking, which the callers have ruled out.
            if (_gameTyping == null) { return false; }
            int frame = _clickFrame;
            bool ours = _ourClick;
            try
            {
                _clickFrame = Time.frameCount; // do not let the postfix ask about this click again
                _ourClick = false;
                return (bool)_gameTyping.Invoke(null, null);
            }
            catch { return false; } // no event system yet
            finally { _clickFrame = frame; _ourClick = ours; }
        }

        /// <summary>Enter closes the game's own message boxes. Leave it to them.</summary>
        private static bool GameWantsEnter()
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null) { return false; }
            try
            {
                DialogSystem dialogs = w.GetSystem<DialogSystem>();
                if (dialogs != null && dialogs.Active) { return true; }
                StrategyUISystem ui = w.GetSystem<StrategyUISystem>();
                return ui != null && ui.StateMachine != null && ui.StateMachine.IsInState(StrategyUIStates.Generic);
            }
            catch { return false; }
        }

        /// <summary>Runner.Update, every frame.</summary>
        internal static void Poll()
        {
            if (!SocialLink.Enabled) { return; }
            bool enter = Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter);
            Guard.Tick(enter || Input.GetKey(KeyCode.Escape) || Input.GetKey(BattleChatKey));
            if (Guard.Blocking || SocialLink.Peer < 0) { return; }
            bool map = ScreenGuard.IsOnStrategy;
            // The same press may have closed the box or ended the typing already, before this runs.
            if (map && (GameWantsEnter() || GameTyping())) { _enterTaken = Time.frameCount; }
            bool open = map ? Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) : Input.GetKeyDown(BattleChatKey);
#if X2COOP_PROBES
            open |= map && Probes.PanelFixProbe.EnterFrame == Time.frameCount;
#endif
            if (open && !GameTyping() && !(map && Time.frameCount - _enterTaken <= 1))
            {
                _openedWithLetter = !map;
                SocialView.StartTyping();
                Guard.Start();
                return;
            }
            if (Input.GetMouseButtonDown(0) && OurClick)
            {
                if (SocialMap.Camera == null) { SocialLink.PlaceBattlePing(Input.mousePosition); return; }
                Vector2 at = SocialMap.ToMap(SocialMap.Camera, Input.mousePosition);
                SocialLink.PlacePing(at.x, at.y);
            }
        }

        /// <summary>A key event that only repeats the key that opened the line.</summary>
        internal static bool IsOpeningKey(Event e)
        {
            return IsEnter(e) || (_openedWithLetter && (e.keyCode == BattleChatKey || (e.character | 0x20) == 't'));
        }

        internal static bool IsEnter(Event e)
        {
            return e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter || e.character == '\n' || e.character == '\r';
        }
    }
}
