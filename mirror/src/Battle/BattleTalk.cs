// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.UI.Elements;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Common.UI.Systems;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Battle
{
    /// <summary>
    /// Conversations in a watched battle. The host's turn machine starts them and events draw them, so no
    /// delta carries them and the guest's parked turn machine never starts its own. The host sends each line
    /// as it appears, the guest shows it on the game's own dialogue screen. No story runs on the guest.
    /// </summary>
    public static class BattleTalk
    {
        private const int KeepLines = 6;         // for a guest who comes in the middle: enough to follow
        // The open screen takes all input, so it must end without the host too. -x2coop.talkLimit=<seconds>
        private static int SilenceLimit { get { return DebugSettings.GetInt("talkLimit", 120); } }

        private const string HostOnly = "The host is in a conversation. Only the host can go on or skip.";

        internal static int Failed;

        private static MethodInfo _worldOf, _next;

        public static void Apply(Harmony patcher)
        {
            _worldOf = AccessTools.PropertyGetter(typeof(CharacterDialogueElement), "World");
            _next = AccessTools.Method(typeof(CharacterDialogueElement), "NextCharacterDialogue");
            if (_worldOf == null || _next == null) { Log.Warn("battle-talk: the dialogue screen is not as expected, conversations are not shared"); return; }
            Patch(patcher, "OnEnter", nameof(OpenPostfix), false);
            Patch(patcher, "ShowDialogue", nameof(LinePostfix), false);
            Patch(patcher, "OnExit", nameof(ClosePostfix), false);
            Patch(patcher, "SkipCharacterDialogue", nameof(SkipPrefix), true);
        }

        private static void Patch(Harmony patcher, string method, string hook, bool prefix)
        {
            try
            {
                MethodInfo m = AccessTools.Method(typeof(CharacterDialogueElement), method);
                if (m == null) { Log.Warn("battle-talk: method not found " + method); return; }
                var h = new HarmonyMethod(AccessTools.Method(typeof(BattleTalk), hook));
                patcher.Patch(m, prefix ? h : null, prefix ? null : h);
                Log.Info("battle-talk: patch-applied " + m.DeclaringType.Name + "." + m.Name);
            }
            catch (Exception ex) { Log.Exception("battle-talk patch " + method, ex); }
        }

        private static World WorldOf(CharacterDialogueElement e) { return _worldOf.Invoke(e, null) as World; }

        // ---- host ----------------------------------------------------------------------

        private static readonly List<BattleTalkMsg> _said = new List<BattleTalkMsg>(); // rebuilds what is on the screen now
        private static readonly List<BattleTalkMsg> _out = new List<BattleTalkMsg>();
        private static World _from;

        private static void OpenPostfix(CharacterDialogueElement __instance) { Told(__instance, TalkKind.Open, null, null); }

        private static void LinePostfix(CharacterDialogueElement __instance, UpdateCharacterDialogueCommand __0)
        {
            // After a skip the story runs on to its end, but the screen takes no more lines and waits for none.
            if (__0 == null || __0.BlockingPromises.Count == 0) { return; }
            Told(__instance, TalkKind.Line, __0.CharacterName, __0.Dialogue);
        }

        private static void ClosePostfix(CharacterDialogueElement __instance) { Told(__instance, TalkKind.Close, null, null); }

        private static void Told(CharacterDialogueElement screen, TalkKind kind, string name, string text)
        {
            try
            {
                if (MirrorState.Mode != MirrorMode.Off || !BattleWatch.Enabled) { return; }
                World w = WorldOf(screen);
                if (!BattleWatch.IsBattle(w)) { return; }
                var m = new BattleTalkMsg { Kind = kind, Name = ShowPopupMsg.Cut(name, BattleTalkMsg.MaxNameBytes), Text = ShowPopupMsg.Cut(text, BattleTalkMsg.MaxTextBytes) };
                if (kind == TalkKind.Close)
                {
                    if (!ReferenceEquals(w, _from)) { return; }
                    _said.Clear();
                    _from = null;
                    _out.Clear();
                }
                else
                {
                    _from = w;
                    Keep(_said, m);
                }
                if (SessionHost.HasGuest && BattleWatch.Open && ReferenceEquals(w, BattleWatch.Live)) { Keep(_out, m); }
            }
            catch (Exception ex) { Note("host " + kind, ex); }
        }

        private static void Keep(List<BattleTalkMsg> list, BattleTalkMsg m)
        {
            if (m.Kind == TalkKind.Open) { list.Clear(); }
            else if (m.Kind == TalkKind.Line && list.Count(o => o.Kind == TalkKind.Line) >= KeepLines) { list.Remove(list.First(o => o.Kind == TalkKind.Line)); }
            list.Add(m);
        }

        /// <summary>Host, every frame.</summary>
        internal static void Flush(Runner r)
        {
            try
            {
                if (_from != null && _from.Disposed) { _said.Clear(); _from = null; }
                if (_out.Count == 0) { return; }
                if (!BattleWatch.Open || !SessionHost.HasGuest) { _out.Clear(); return; }
                if (MirrorState.HostJoinFreeze) { return; }
                foreach (BattleTalkMsg m in _out)
                {
                    m.SessionId = r.SessionId;
                    byte[] data = MsgCodec.Encode(m);
                    if (data == null) { continue; }
                    r.Transport.Send(SessionHost.GuestPeerId, MsgCodec.ChannelFor(m.Type), data, 0, data.Length, MsgCodec.DeliveryFor(m.Type));
                    if (m.Kind != TalkKind.Line) { Log.Info("battle-talk: told the guest, conversation " + (m.Kind == TalkKind.Open ? "opened" : "closed")); }
                }
                _out.Clear();
            }
            catch (Exception ex) { _out.Clear(); Note("send", ex); }
        }

        /// <summary>A copy of the battle is being cut. A conversation is not part of it, so an open one is told again.</summary>
        internal static void NewCopy(World w)
        {
            _out.Clear();
            if (!ReferenceEquals(w, _from)) { return; }
            // It may have ended while the host was not sharing the battle.
            if (w.GetSystem<CharacterDialogueSystem>().IsHandlingDialogue) { _out.AddRange(_said); }
            else { _said.Clear(); _from = null; }
        }

        // ---- guest ---------------------------------------------------------------------

        private static readonly Queue<BattleTalkMsg> _in = new Queue<BattleTalkMsg>();
        private static World _shown; // the battle whose dialogue screen we opened
        private static float _heard, _nextSay;
        private static int _lines;

        internal static void OnTalk(BattleTalkMsg m)
        {
            if (!BattleMirror.Watching) { return; }
            _heard = Time.realtimeSinceStartup;
            // Either one makes what is still waiting old news.
            if (m.Kind != TalkKind.Line) { _in.Clear(); }
            if (_in.Count < 40) { _in.Enqueue(m); }
        }

        /// <summary>Guest, every frame. Not from the message itself: the screen cannot change while the world applies deltas.</summary>
        internal static void Tick()
        {
            if (_shown == null && _in.Count == 0) { return; }
            try { Step(); }
            catch (Exception ex)
            {
                Note("guest", ex);
                _in.Clear();
                if (_shown != null) { Close("an error"); }
            }
        }

        private static void Step()
        {
            // Not Ended: the battle stays on the screen for a while after the host is gone, and nobody would close this.
            World w = MirrorState.Mode == MirrorMode.Active && BattleMirror.Watching && !Rejoin.Busy && !SessionClient.HostBusy ? SaveReceiver.MirrorWorld : null;
            if (_shown != null && !ReferenceEquals(w, _shown))
            {
                if (!_shown.Disposed && _shown.IsMutationDelayed()) { return; }
                Close("the host's battle is gone");
            }
            if (w == null || w.Disposed) { _in.Clear(); return; }
            if (w.IsMutationDelayed()) { return; }
            if (Time.realtimeSinceStartup - _heard > SilenceLimit)
            {
                _in.Clear();
                if (_shown != null) { Close("nothing new from the host for " + SilenceLimit + " s"); }
                return;
            }
            if (_in.Count == 0) { return; }

            BattleTalkMsg m = _in.Peek();
            if (m.Kind == TalkKind.Close)
            {
                _in.Dequeue();
                if (_shown != null) { Close("by the host"); }
                return;
            }
            if (_shown == null) { Open(w); }
            else if (m.Kind == TalkKind.Open) { w.HandleEvent(new ClearCharacterDialogueCommand()); }
            if (m.Kind == TalkKind.Open) { _in.Dequeue(); return; }

            // The screen would wait for its own fade-in by itself, but for ever if it closes before that.
            CharacterDialogueElement screen = w.GetSystem<CharacterDialogueSystem>().GetElements().OfType<CharacterDialogueElement>().FirstOrDefault(e => e.IsVisible);
            if (screen == null) { return; }
            _in.Dequeue();
            _next.Invoke(screen, null); // the line before may still be typing
            w.HandleEvent(new UpdateCharacterDialogueCommand { CharacterName = m.Name, Dialogue = m.Text });
            _lines++;
        }

        private static void Open(World w)
        {
            _shown = w;
            _lines = 0;
            w.HandleEvent(new BeginCharacterDialogueCommand());
            if (!w.GetSystem<CharacterDialogueSystem>().IsHandlingDialogue) { throw new InvalidOperationException("the dialogue screen did not open"); }
            Log.Info("battle-talk: the host's conversation opened");
            BattleClicks.Say(HostOnly); // the screen itself says that Space goes on
        }

        private static void Close(string why)
        {
            World w = _shown;
            _shown = null; // first: whatever fails below must not come back every frame
            Log.Info("battle-talk: conversation closed, " + why + ", lines=" + _lines);
            if (w.Disposed) { return; }
            try { w.HandleEvent(new EndCharacterDialogueCommand()); }
            catch (Exception ex) { Note("close", ex); }
        }

        private static bool SkipPrefix(CharacterDialogueElement __instance)
        {
            try
            {
                if (_shown == null || !ReferenceEquals(WorldOf(__instance), _shown)) { return true; }
                if (Time.realtimeSinceStartup >= _nextSay)
                {
                    _nextSay = Time.realtimeSinceStartup + 2f;
                    BattleClicks.Say(HostOnly);
                }
                return false;
            }
            catch (Exception ex) { Note("skip", ex); return true; }
        }

        private static void Note(string what, Exception ex)
        {
            if (Failed++ < 5) { Log.Exception("battle-talk " + what, ex); }
        }
    }
}
