#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Systems;
using Common.Content;
using Common.Content.Descriptors;
using Common.Ink;
using Common.UI.Elements;
using HarmonyLib;
using UnityEngine;
using X2Coop.Session;
using X2Coop.Social;
using Xenonauts.GroundCombat;
using Xenonauts;
using Xenonauts.Common.UI.Systems;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only. -x2coop.battleTalk=seconds on both PCs, with battleProbe and battleProbeNet=1: the host starts the
    /// game's own conversations in the ready-made battle and leaves each line on the screen that long. The first is the general's
    /// and is read to the end, the second is skipped. With -x2coop.talkLimit=10 on the guest (and on the host) there is a third,
    /// in which the host is silent for longer than that. The words are not logged, only how long they are.
    /// At the end each player pings a soldier, through the same picking as a click. -x2coop.pingOnly=1 on both: only that.
    /// </summary>
    internal static class BattleTalkProbe
    {
        internal static bool On { get { return LineTime > 0; } }

        private static int LineTime { get { return DebugSettings.GetInt("battleTalk", 0); } }
        private static int Limit { get { return DebugSettings.GetInt("talkLimit", 120); } }
        private static bool PingOnly { get { return DebugSettings.GetInt("pingOnly", 0) == 1; } }
        private static bool Silent { get { return Limit <= 30; } }

        internal static IEnumerable<bool> RunHost()
        {
            World w = BattleOrders.BattleWorld();
            if (PingOnly)
            {
                float since = Time.realtimeSinceStartup;
                while (!SocialLink.Pings.Any(p => p.Battle && !p.FromHost) && Time.realtimeSinceStartup - since < 100f) { yield return true; }
                foreach (bool b in Pings(w)) { yield return b; }
                foreach (bool b in Wait(6f)) { yield return b; }
                yield break;
            }
            foreach (bool b in Wait(5f)) { yield return b; }

            foreach (bool b in Begin(w, "atlas_general")) { yield return b; }
            int read = 0;
            while (Open(w) && read < 20)
            {
                foreach (bool b in Wait(LineTime)) { yield return b; }
                Log.Info("bprobe: talk, the host reads " + Seen(w));
                Press(w, "NextCharacterDialogue");
                read++;
                foreach (bool b in Wait(1f)) { yield return b; }
            }
            BattleProbe.Check("talk: the host read it to the end", read > 1 && !Open(w), read + " lines");
            foreach (bool b in Wait(5f)) { yield return b; }

            foreach (bool b in Begin(w, "cleaner_reinforcement")) { yield return b; }
            foreach (bool b in Wait(LineTime)) { yield return b; }
            foreach (bool b in Skip(w)) { yield return b; }

            if (Silent)
            {
                // The game binds a story's functions and never lets go of them, so each one can only be played once.
                foreach (bool b in Begin(w, "intro_atlas_base")) { yield return b; }
                foreach (bool b in Wait(Limit + 6f)) { yield return b; }
                Press(w, "NextCharacterDialogue");
                foreach (bool b in Wait(LineTime + 2f)) { yield return b; }
                foreach (bool b in Skip(w)) { yield return b; }
            }
            foreach (bool b in Pings(w)) { yield return b; }
            foreach (bool b in Wait(5f)) { yield return b; }
        }

        private static IEnumerable<bool> Pings(World w)
        {
            foreach (bool b in Wait(2f)) { yield return b; }
            bool host = SocialLink.IsHost;
            List<Entity> men = BattleOrders.Player(w).Controlling().Where(e => e.IsAlive() && e.HasAddress()).ToList();
            Common.Boards.Address want = (host ? men.First() : men.Last()).Address().value, got = Common.Boards.Address.EMPTY;
            Vector3 there;
            bool placed = SocialBattle.Place(want.floor, want.i, want.j, out there);
            Vector3 screen = placed ? SocialBattle.Camera.WorldToScreenPoint(there) : Vector3.zero;
            bool sent = placed && SocialBattle.Under(screen, out got) && SocialLink.PlaceBattlePing(screen);
            BattleProbe.Check("ping: a click on a soldier marks that tile", sent && got.floor == want.floor && Math.Abs(got.i - want.i) <= 1 && Math.Abs(got.j - want.j) <= 1,
                "wanted " + want.floor + "," + want.i + "," + want.j + " got " + got.floor + "," + got.i + "," + got.j);
            float from = Time.realtimeSinceStartup;
            while (!SocialLink.Pings.Any(p => p.Battle && p.FromHost != host) && Time.realtimeSinceStartup - from < 30f) { yield return true; }
            BattleProbe.Check("ping: the other player's mark arrives", SocialLink.Pings.Any(p => p.Battle && p.FromHost != host), "after " + (int)(Time.realtimeSinceStartup - from) + " s");
        }

        internal static IEnumerable<bool> RunGuest()
        {
            if (PingOnly)
            {
                float since = Time.realtimeSinceStartup;
                while ((W == null || SocialBattle.Camera == null) && Time.realtimeSinceStartup - since < 100f) { yield return true; }
                foreach (bool b in Pings(W)) { yield return b; }
                foreach (bool b in Wait(6f)) { yield return b; }
                yield break;
            }
            string[] ends = Silent ? new[] { "read", "skipped", "host silent", "host back" } : new[] { "read", "skipped" };
            foreach (string end in ends)
            {
                float from = Time.realtimeSinceStartup;
                while (Text(W) == null && Time.realtimeSinceStartup - from < 400f) { yield return true; }
                BattleProbe.Check("talk (" + end + "): the guest sees who speaks and what", !string.IsNullOrEmpty(Text(W)), Seen(W));
                if (Text(W) == null) { yield break; }
                Press(W, "SkipCharacterDialogue");
                Press(W, "NextCharacterDialogue");
                yield return true;
                yield return true;
                BattleProbe.Check("talk (" + end + "): the guest cannot end it", Open(W), "told: " + BattleClicks.Line);
                from = Time.realtimeSinceStartup;
                string last = null;
                while (Open(W) && Time.realtimeSinceStartup - from < 200f)
                {
                    string now = Seen(W);
                    if (now != last && Text(W) != null) { last = now; Log.Info("bprobe: talk, the guest reads " + now); }
                    yield return true;
                }
                BattleProbe.Check("talk (" + end + "): it goes away", !Open(W), "after " + (int)(Time.realtimeSinceStartup - from) + " s");
            }
            if (W != null) { foreach (bool b in Pings(W)) { yield return b; } }
        }

        private static World W { get { return BattleMirror.Watching ? SaveReceiver.MirrorWorld : null; } }

        private static IEnumerable<bool> Begin(World w, string story)
        {
            AssetDescriptor d = AssetDescriptor.Construct<InkStoryAsset>(story, GameScreens.GroundCombat);
            AssetReference.ContentManager.Load(d);
            w.QueueEventAsPromise(new BeginInkStoryCommand { StoryReference = AssetReference.AssetFromDescriptor<InkStoryAsset>(d) });
            float from = Time.realtimeSinceStartup;
            while (Text(w) == null && Time.realtimeSinceStartup - from < 20f) { yield return true; }
            BattleProbe.Check("talk: " + story + " opens on the host", Text(w) != null, Seen(w));
        }

        private static IEnumerable<bool> Skip(World w)
        {
            Press(w, "SkipCharacterDialogue");
            float from = Time.realtimeSinceStartup;
            while (Open(w) && Time.realtimeSinceStartup - from < 10f) { yield return true; }
            BattleProbe.Check("talk: skipped on the host", !Open(w), Seen(w));
            foreach (bool b in Wait(5f)) { yield return b; }
        }

        private static IEnumerable<bool> Wait(float seconds)
        {
            float to = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < to) { yield return true; }
        }

        private static bool Open(World w) { return w != null && !w.Disposed && w.GetSystem<CharacterDialogueSystem>().IsHandlingDialogue; }

        private static CharacterDialogueElement Screen(World w)
        {
            return !Open(w) ? null : w.GetSystem<CharacterDialogueSystem>().GetElements().OfType<CharacterDialogueElement>().FirstOrDefault(e => e.IsVisible);
        }

        private static void Press(World w, string key)
        {
            CharacterDialogueElement e = Screen(w);
            if (e != null) { AccessTools.Method(typeof(CharacterDialogueElement), key).Invoke(e, null); }
        }

        /// <summary>The words in the newest box, as the player reads them, or null.</summary>
        private static string Text(World w)
        {
            CharacterDialogueElement e = Screen(w);
            object box = e == null ? null : Boxes(e).LastOrDefault();
            return box == null ? null : Traverse.Create(box).Field("text").Property("text").GetValue() as string;
        }

        private static IEnumerable<object> Boxes(CharacterDialogueElement e) { return ((IEnumerable)Traverse.Create(e).Field("_dialogues").GetValue()).Cast<object>(); }

        private static string Seen(World w)
        {
            CharacterDialogueElement e = Screen(w);
            if (e == null) { return "nothing"; }
            string text = Text(w);
            return "left=" + Head(e, "leftTalkingHeadController") + " right=" + Head(e, "rightTalkingHeadController") + " boxes=" + Boxes(e).Count()
                + " newest=" + (text == null ? "none" : text.Length + " letters");
        }

        private static string Head(CharacterDialogueElement e, string side) { return (Traverse.Create(e).Field(side).Property("Target").GetValue() as string) ?? "-"; }
    }
}
#endif
