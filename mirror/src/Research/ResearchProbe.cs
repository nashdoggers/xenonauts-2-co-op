#if X2COOP_PROBES
using System;
using System.Text;
using Artitas;
using Chungus.Coop.Game.StrategyCommands.GuestResearch;
using Common.Components;
using Common.Mechanics.Factions;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Research
{
    /// <summary>
    /// Scripted research orders for hidden test pairs. Both sides: researchLog=&lt;ms&gt; logs that
    /// copy's own queue when it changes. Host: researchUnlock=&lt;n&gt; makes n locked projects
    /// startable and long, loseOrderSeq / loseReceiptSeq drop one message, researchOffMs switches the
    /// box off, on, and twice in one frame. Guest: autoResearch=&lt;ms&gt; walks through the
    /// orders below, starting at autoResearchFrom.
    /// </summary>
    internal static class ResearchProbe
    {
        private static float _nextLog, _at, _offAt, _rejoinAt;
        private static string _last;
        private static int _step, _offStep, _first, _views;
        private static bool _unlocked, _orderLost, _receiptLost;
        private static Request _sent;
        private static ResearchViewMsg _seen;

        internal static void Tick(Runtime.Runner runner, float now)
        {
            try
            {
                Watch(now);
                bool host = runner.Transport != null && runner.Transport.CurrentRole == NetTransport.Role.Host;
                if (host) { Host(now); } else { Guest(runner, now); }
            }
            catch (Exception ex) { Log.Exception("dev research", ex); }
        }

        // ---- both ----
        private static void Watch(float now)
        {
            int ms = DebugSettings.GetInt("researchLog", 0);
            World w = Session.ScreenGuard.StrategyWorld;
            if (ms <= 0 || now < _nextLog || w == null || !w.Initialized) { return; }
            _nextLog = now + ms / 1000f;
            var b = new StringBuilder();
            Entity player = w.GetPlayer(XenonautsConstants.Players.XENONAUT);
            if (player == null || !player.HasProjectQueues()) { return; }
            Entity queue = player.ProjectQueues().Research();
            b.Append("capacity=").Append(queue.ProjectQueueCapacity().value).Append(" queue=[");
            foreach (Entity t in queue.ProjectQueue()) { Add(b, t.Project().Value, t); }
            b.Append("] available=[");
            foreach (Entity p in w.GetSystem<ResearchSystem>().GetAvailableResearchProjects()) { Add(b, p, p); }
            string s = b.Append(']').ToString();
            if (s == _last) { return; }
            _last = s;
            Log.Info("dev: research state " + s);
        }

        private static void Add(StringBuilder b, Entity project, Entity progress)
        {
            b.Append(project.Name().value).Append(' ').Append(progress.ProgressPoints().ToString())
                .Append(project.ProjectMeta().Has(ProjectMetaComponent.Type.Cancellable) ? "" : " fixed").Append("; ");
        }

        // ---- host ----
        private static void Host(float now)
        {
            if (Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze || Replication.DeltaSender.PosSent == 0) { return; }
            int n = DebugSettings.GetInt("researchUnlock", 0);
            if (n > 0 && !_unlocked) { _unlocked = true; Unlock(Session.ScreenGuard.StrategyWorld, n); }
            int off = DebugSettings.GetInt("researchOffMs", 0);
            if (off <= 0 || _offStep > 3) { return; }
            if (_offAt == 0f) { _offAt = now + off / 1000f; return; }
            if (now < _offAt) { return; }
            _offAt = now + 5f;
            _offStep++;
            Log.Info("dev: host box step " + _offStep);
            if (_offStep == 1) { ResearchLink.HostAllows = false; }
            else if (_offStep == 2) { ResearchLink.HostAllows = true; }
            else if (_offStep == 3) { ResearchLink.HostAllows = false; ResearchLink.HostAllows = true; }
            else { Flip(Session.ScreenGuard.StrategyWorld); }
        }

        private static void Unlock(World w, int n)
        {
            foreach (Entity p in w.FindAllEntitiesMatching(Matcher.All<ProjectMetaComponent>()))
            {
                if (n == 0) { break; }
                if (!p.HasProjectType() || p.ProjectType().value != ProjectType.Research().value || !p.HasUnlockedStateMachine()
                    || !p.UnlockedStateMachine().IsInState(UnlockedStateMachineComponent.States.Locked)
                    || string.IsNullOrEmpty(p.Name().value) || !p.ProjectMeta().Has(ProjectMetaComponent.Type.Cancellable)
                    || p.ProjectMeta().Has(ProjectMetaComponent.Type.Automatic) || p.HasProjectTasks()) { continue; }
                p.AddPrerequisites();
                p.AddProgressPoints(0f, 0f, 200000f);
                n--;
                Log.Info("dev: research unlocks \"" + p.Name().value + "\"");
            }
        }

        // Locks and unlocks a project in one frame: the next scan alone could not tell.
        private static void Flip(World w)
        {
            foreach (Entity p in w.GetSystem<ResearchSystem>().GetAvailableResearchProjects())
            {
                Log.Info("dev: host flips \"" + p.Name().value + "\"");
                p.TriggerUnlockedStateMachine(UnlockedStateMachineComponent.Triggers.Lock);
                p.TriggerUnlockedStateMachine(UnlockedStateMachineComponent.Triggers.Unlock);
                return;
            }
        }

        internal static bool Lose(string what, long seq, ref bool done)
        {
            if (done || seq != DebugSettings.GetInt(what, 0)) { return false; }
            done = true;
            Log.Info("dev: " + what + " " + seq);
            return true;
        }

        internal static bool LoseOrder(long seq) { return Lose("loseOrderSeq", seq, ref _orderLost); }
        internal static bool LoseReceipt(long seq) { return Lose("loseReceiptSeq", seq, ref _receiptLost); }

        // ---- guest ----
        private static void Guest(Runtime.Runner runner, float now)
        {
            int ms = DebugSettings.GetInt("autoResearch", 0);
            if (_step == 0) { _step = DebugSettings.GetInt("autoResearchFrom", 1) - 1; }
            if (_rejoinAt > 0f && now >= _rejoinAt)
            {
                _rejoinAt = 0f;
                Log.Info("dev: rejoining");
                runner.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort));
            }
            ResearchViewMsg v = ResearchLink.GuestView;
            if (!ReferenceEquals(v, _seen))
            {
                _seen = v;
                _views++;
                Log.Info(v == null ? "dev: no research list" : "dev: list n=" + _views + " epoch=" + MsgCodec.ShortId(v.Epoch) + " revision="
                    + v.Revision + " used=" + v.LastSequence + " active=" + v.Active + " [" + string.Join(", ", v.Names) + "]");
            }
            if (ms <= 0 || v == null || v.Keys.Length < 3 || ResearchLink.Waiting
                || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { return; }
            if (_step == 0 && v.Active != 0) { return; } // the first project of a campaign cannot be cancelled
            if (_at == 0f) { _at = now + ms / 1000f; return; }
            if (now < _at) { return; }
            _at = now + ms / 1000f;
            int last = v.Keys[v.Keys.Length - 1], other = v.Keys[1];
            switch (++_step)
            {
                case 1: Say("start"); _first = last; ResearchLink.Order(last); break;
                case 2: Say("change"); ResearchLink.Order(other); break;
                case 3: Say("change back"); ResearchLink.Order(_first); break;
                case 4: Say("reused number, other project"); Raw(v, v.LastSequence, v.Revision, other); break;
                case 5: Say("old revision"); Raw(v, v.LastSequence + 1, v.Revision - 1, other); break;
                case 6: Say("the same packet again"); ResearchLink.SendOrder(Wire.Encode(_sent)); break;
                case 7: Say("30 packets at once"); for (int i = 0; i < 30; i++) { ResearchLink.SendOrder(Wire.Encode(_sent)); } break;
                case 8: Say("order lost"); ResearchLink.Order(other); break;
                case 9: Say("answer lost"); ResearchLink.Order(last); break;
                case 10: Say("resync"); Session.SessionClient.RequestResync(ResyncReason.ManualRequest, "dev research"); break;
                case 11: Say("after resync"); ResearchLink.Order(other); break;
                case 12: Say("leave"); _rejoinAt = now + 4f; runner.Transport.Stop(); break;
                case 13: Say("after rejoining"); ResearchLink.Order(last); break;
                case 14: Say("script done"); break;
            }
        }

        private static void Say(string what) { Log.Info("dev: step " + _step + " " + what); }

        private static void Raw(ResearchViewMsg v, long seq, long revision, int target)
        {
            _sent = new Request { Action = ActionKind.Change, Epoch = v.Epoch, Sequence = seq, Revision = revision, ExpectedActive = v.Active, Target = target };
            ResearchLink.SendOrder(Wire.Encode(_sent));
        }
    }
}
#endif
