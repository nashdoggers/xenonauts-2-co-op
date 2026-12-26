// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Artitas;
using Artitas.Utils;
using Common.DataStructures;
using Common.Mechanics.Factions;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.Prerequisites;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;
using UnlockedStates = Common.Components.UnlockedStateMachineComponent.States;
using MetaType = Xenonauts.Strategy.Components.ProjectMetaComponent.Type;

namespace X2Coop.Orders
{
    /// <summary>
    /// Lets the guest ask for workshop projects. Off until the host switches it on in the panel
    /// (or starts with -x2coop.guestEngineering=1). The guest only asks. The host checks the order
    /// with the game's own rules, queues it the way the engineering screen does, and the queue,
    /// money and materials come back through the mirror. Cancelling and lowering a quantity give
    /// money back, so they stay with the host.
    /// </summary>
    internal static class EngineeringLink
    {
        internal const string Title = "Manufacturing";

        private static Runtime.Runner _runner;

        // ---- host ----
        private sealed class Row
        {
            internal int Key;
            internal Entity Base, Queue;
            internal string Name, Signature;
            internal long Revision;
            internal bool Staffed;
        }

        private static bool? _allowed;
        private static World _world;
        private static Guid _session, _epoch;
        private static EngineeringGate _gate;
        private static readonly Dictionary<EntityReference, int> Keys = new Dictionary<EntityReference, int>();
        private static List<Row> _rows = new List<Row>();
        private static readonly List<Entity> Projects = new List<Entity>();
        private static readonly List<string> Notices = new List<string>();
        private static int _nextKey, _failures, _toldLimited;
        private static long _nextRevision;
        private static byte[] _sent;
        private static float _nextScan;

        /// <summary>The host's choice. The guest cannot change it and is not asked.</summary>
        internal static bool Allowed
        {
            get
            {
                if (!_allowed.HasValue) { _allowed = DebugSettings.GetInt("guestEngineering", UI.Permissions.Start) != 0; }
                return _allowed.Value;
            }
            set
            {
                if (Allowed == value) { return; }
                _allowed = value;
                _nextScan = 0f;
                Log.Info("engineering: guest orders " + (value ? "allowed" : "not allowed"));
            }
        }

        private static bool Ready()
        {
            World w = _world;
            return w != null && ReferenceEquals(w, Session.ScreenGuard.StrategyWorld)
                && !w.Disposed && w.Initialized && !w.IsInIllegalState && !w.IsMutationDelayed()
                && !Mirror.MirrorState.HostJoinFreeze && Session.SessionHost.GuestPeerId >= 0;
        }

        /// <summary>Main thread, every frame, both roles.</summary>
        internal static void Tick(Runtime.Runner runner, float now)
        {
            _runner = runner;
            NetTransport t = runner.Transport;
            if (t == null) { return; }
            if (t.CurrentRole == NetTransport.Role.Guest) { GuestTick(now); ProjectClicks.Tick(runner.SessionId, now); return; }
            int peer = Session.SessionHost.GuestPeerId;
            if (t.CurrentRole != NetTransport.Role.Host || peer < 0 || now < _nextScan || _failures > 5
                || Mirror.MirrorState.HostJoinFreeze || Replication.DeltaSender.PosSent == 0) { return; }
            _nextScan = now + 1f;
            if (!Allowed)
            {
                if (_sent != null && Send(peer, new EngineeringViewMsg { SessionId = _session, Epoch = _epoch })) { Drop(); }
                return;
            }
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null) { return; }
            try
            {
                if (_gate == null || !ReferenceEquals(w, _world) || runner.SessionId != _session)
                {
                    Drop();
                    _world = w;
                    _session = runner.SessionId;
                    _epoch = Guid.NewGuid();
                    _gate = new EngineeringGate(_epoch);
                    Log.Info("engineering: host gate open");
                }
                if (Ready()) { Read(); Publish(peer); }
            }
            catch (Exception ex)
            {
                Drop();
                _failures++;
                _nextScan = now + 10f;
                Log.Exception("engineering scan", ex);
            }
        }

        private static void Drop()
        {
            _world = null;
            _gate = null;
            _sent = null;
            _rows = new List<Row>();
            Projects.Clear();
            Keys.Clear();
        }

        private static int Key(Entity e)
        {
            var r = new EntityReference(e); // carries the generation, so a recycled entity gets a new key
            int key;
            if (!Keys.TryGetValue(r, out key)) { Keys[r] = key = ++_nextKey; }
            return key;
        }

        /// <summary>Read the live queues and projects. A base whose queue changed gets a new revision.</summary>
        private static void Read()
        {
            var engineering = _world.GetSystem<EngineeringSystem>();
            var rows = new List<Row>();
            foreach (Entity b in _world.GetSystem<GeoBaseSystem>().GetAliveGeoBases())
            {
                if (rows.Count >= EngineeringLimits.Bases || !b.HasProjectQueues()) { continue; }
                Entity q = null;
                foreach (Entity e in b.ProjectQueues())
                {
                    if (e.HasProjectQueue() && e.ProjectType().Is(ProjectType.Engineering())) { q = e; break; }
                }
                if (q == null || q.ProjectQueue().Count > EngineeringLimits.Queue) { continue; }
                var row = new Row { Key = Key(b), Base = b, Queue = q, Name = NameOf(b, "Base") };
                row.Staffed = engineering.CalculateTotalProgressPointProduction(b, q) > 0f;
                var sig = new StringBuilder();
                sig.Append(Key(q)).Append('/').Append(q.ProjectQueueCapacity().value).Append('/').Append(row.Staffed);
                foreach (Entity task in q.ProjectQueue())
                {
                    sig.Append('|').Append(Key(task)).Append(':').Append(Key(task.Project().Value)).Append(':').Append(Total(task));
                }
                row.Signature = sig.ToString();
                Row old = _rows.Find(x => x.Key == row.Key);
                row.Revision = old != null && old.Signature == row.Signature ? old.Revision : ++_nextRevision;
                rows.Add(row);
            }
            _rows = rows;

            // The same list the engineering screen shows: unlocked, and not a one-off that is already queued.
            Projects.Clear();
            foreach (Entity p in _world.FindAllEntitiesMatching(StrategyArchetypes.EngineeringProject.Matcher))
            {
                if (Projects.Count >= EngineeringLimits.Items) { break; }
                if (!p.HasUnlockedStateMachine() || !p.IsInUnlockedStateMachine(UnlockedStates.Unlocked)) { continue; }
                if (!p.ProjectMeta().Has(MetaType.Repeatable) && p.HasProjectTasks()) { continue; }
                Projects.Add(p);
            }
            Projects.Sort((x, y) => string.CompareOrdinal(NameOf(x, ""), NameOf(y, "")));
        }

        private static void Publish(int peer)
        {
            var msg = new EngineeringViewMsg
            {
                SessionId = _session, Allowed = true, Epoch = _epoch, LastSequence = _gate.LastSequence,
                Items = new EngineeringItem[Projects.Count], Bases = new EngineeringBase[_rows.Count],
            };
            for (int i = 0; i < Projects.Count; i++)
            {
                Entity p = Projects[i];
                msg.Items[i] = new EngineeringItem { Key = Key(p), Name = NameOf(p, "Project"), Cost = CostOf(p), Id = p.ID };
            }
            for (int i = 0; i < _rows.Count; i++)
            {
                Row row = _rows[i];
                ProjectQueueComponent queue = row.Queue.ProjectQueue();
                var b = msg.Bases[i] = new EngineeringBase
                {
                    Key = row.Key, Name = row.Name, Revision = row.Revision, Staffed = row.Staffed,
                    Capacity = row.Queue.ProjectQueueCapacity().value,
                    Queue = new EngineeringTask[queue.Count], Can = new byte[Projects.Count], QueueId = row.Queue.ID,
                };
                for (int k = 0; k < queue.Count; k++)
                {
                    Entity task = queue[k];
                    b.Queue[k] = new EngineeringTask
                    {
                        Key = Key(task), Name = NameOf(task.Project().Value, "Project"),
                        Done = Mathf.RoundToInt(task.Quantity().Value), Total = Total(task), Id = task.ID,
                    };
                }
                for (int k = 0; k < Projects.Count; k++)
                {
                    b.Can[k] = queue.CanEnqueueProjectFast(row.Queue, Projects[k]) ? (byte)1 : (byte)0;
                }
            }
            byte[] wire = MsgCodec.Encode(msg);
            if (wire == null || (_sent != null && SameBytes(wire, _sent)) || !SendWire(peer, msg.Type, wire)) { return; }
            _sent = wire;
            Log.Info("engineering: view sent bases=" + msg.Bases.Length + " projects=" + msg.Items.Length
                + " bytes=" + wire.Length + " last=" + msg.LastSequence);
        }

        internal static void OnOrder(int peer, EngineeringOrderMsg msg)
        {
            if (!Allowed || _gate == null || peer != Session.SessionHost.GuestPeerId || msg.SessionId != _session) { return; }
            bool ran;
            EngineeringReceiptMsg r = _gate.Handle(msg, Time.realtimeSinceStartup, Run, out ran);
            if (r == null)
            {
                if (_gate.Limited >= _toldLimited + 20 || _toldLimited == 0)
                {
                    _toldLimited = _gate.Limited;
                    Log.Warn("engineering: too many orders, ignored " + _gate.Limited + " so far");
                }
                return;
            }
            Log.Info("engineering: order seq=" + msg.Sequence + " " + msg.Action + " units=" + msg.Units + " -> " + r.Result
                + (ran ? "" : " (not run)") + " queued=" + r.Units + " spent=" + r.Spent
                + (r.Detail.Length > 0 ? " [" + r.Detail + "]" : ""));
            r.SessionId = _session;
            Send(peer, r);
            _nextScan = 0f; // show the result at once
            if (r.Result == EngineeringResult.Unsure)
            {
                Tell("A guest order failed half way. Check the workshop queue.");
                Drop(); // a new epoch reads the queues afresh; nothing is tried again
            }
        }

        /// <summary>One order, start to end, in this frame. Anything thrown after the first write is Unsure.</summary>
        private static EngineeringReceiptMsg Run(EngineeringOrderMsg o)
        {
            bool wrote = false;
            try
            {
                // The host may be deciding about this very queue or money.
                if (!Ready() || Session.HostHands.Deciding(_world)) { return EngineeringGate.Answer(o, EngineeringResult.NotReady); }
                Read();
                Row row = _rows.Find(x => x.Key == o.Base);
                if (row == null) { return EngineeringGate.Answer(o, EngineeringResult.Unknown); }
                if (row.Revision != o.Revision) { return EngineeringGate.Answer(o, EngineeringResult.QueueChanged); }
                if (o.Action == EngineeringAction.MoveUp) { return MoveUp(o, row, ref wrote); }
                if (o.Action == EngineeringAction.More && o.Units >= 1 && o.Units <= EngineeringLimits.More)
                {
                    return More(o, row, ref wrote);
                }
                if ((o.Action == EngineeringAction.Add || o.Action == EngineeringAction.AddUnstaffed)
                    && o.Units >= 1 && o.Units <= EngineeringLimits.Units)
                {
                    return Add(o, row, ref wrote);
                }
                return EngineeringGate.Answer(o, EngineeringResult.BadOrder);
            }
            catch (Exception ex)
            {
                Log.Exception("engineering order", ex);
                return EngineeringGate.Answer(o, wrote ? EngineeringResult.Unsure : EngineeringResult.NotReady);
            }
        }

        private static EngineeringReceiptMsg MoveUp(EngineeringOrderMsg o, Row row, ref bool wrote)
        {
            ProjectQueueComponent queue = row.Queue.ProjectQueue();
            int at = -1;
            for (int i = 0; i < queue.Count; i++) { if (Key(queue[i]) == o.Target) { at = i; break; } }
            if (at < 0) { return EngineeringGate.Answer(o, EngineeringResult.Unknown); }
            if (at == 0) { return EngineeringGate.Answer(o, EngineeringResult.Refused, "Already first."); }
            Entity task = queue[at];
            wrote = true;
            bool moved = queue.MoveProjectTaskUp(row.Queue, task);
            if (!moved || row.Queue.ProjectQueue()[at - 1] != task)
            {
                return EngineeringGate.Answer(o, EngineeringResult.Unsure);
            }
            Tell("Guest moved " + NameOf(task.Project().Value, "a project") + " up at " + row.Name + ".");
            EngineeringReceiptMsg r = EngineeringGate.Answer(o, EngineeringResult.Applied);
            r.Units = Total(task);
            return r;
        }

        /// <summary>The engineering screen's own steps, one unit at a time, so every unit is checked against what is left.</summary>
        private static EngineeringReceiptMsg Add(EngineeringOrderMsg o, Row row, ref bool wrote)
        {
            Entity project = Projects.Find(p => Key(p) == o.Target);
            if (project == null) { return EngineeringGate.Answer(o, EngineeringResult.Unknown); }
            if (!row.Staffed && o.Action != EngineeringAction.AddUnstaffed) { return EngineeringGate.Answer(o, EngineeringResult.NoEngineers); }
            var system = _world.GetSystem<ProjectSystem>();
            float before = Money(_world);
            int done = 0;
            string why = "";
            while (done < o.Units)
            {
                ProjectQueueComponent queue = row.Queue.ProjectQueue();
                Entity last = queue.Count > 0 ? queue[queue.Count - 1] : null;
                if (last != null && last.Project().Value == project && system.CanIncreaseProjectTaskQuantity(last))
                {
                    int had = Total(last);
                    wrote = true;
                    last.DeltaQuantityMaximum(1f);
                    if (Total(last) != had + 1) { return EngineeringGate.Answer(o, EngineeringResult.Unsure); }
                    done++;
                    continue;
                }
                Result verdict = queue.CanEnqueueProjectSlow(row.Queue, project);
                if (!verdict.Succeeded)
                {
                    why = Clean(verdict.FormattedMessages, 200);
                    break;
                }
                int count = queue.Count;
                wrote = true;
                Entity task = queue.EnqueueProject(row.Queue, project);
                queue = row.Queue.ProjectQueue();
                if (task == null || queue.Count != count + 1 || queue[count] != task)
                {
                    return EngineeringGate.Answer(o, EngineeringResult.Unsure);
                }
                done += Math.Max(1, Total(task));
                // The game fills these up by itself; a one-off can only be queued once.
                if (project.ProjectMeta().Has(MetaType.QueueMaxQuantity) || !project.ProjectMeta().Has(MetaType.Repeatable)) { break; }
            }
            return Report(o, row, project, done, before, why);
        }

        /// <summary>The plus button of a queue entry: that entry and no other, one unit at a time as the game does it.</summary>
        private static EngineeringReceiptMsg More(EngineeringOrderMsg o, Row row, ref bool wrote)
        {
            Entity task = null;
            foreach (Entity t in row.Queue.ProjectQueue()) { if (Key(t) == o.Target) { task = t; break; } }
            if (task == null) { return EngineeringGate.Answer(o, EngineeringResult.Unknown); }
            var system = _world.GetSystem<ProjectSystem>();
            Entity project = task.Project().Value;
            float before = Money(_world);
            int done = 0;
            string why = "";
            while (done < o.Units && system.CanIncreaseProjectTaskQuantity(task))
            {
                int had = Total(task);
                wrote = true;
                task.DeltaQuantityMaximum(1f);
                if (Total(task) != had + 1) { return EngineeringGate.Answer(o, EngineeringResult.Unsure); }
                done++;
            }
            if (done < o.Units)
            {
                // The game greys out its button without a word. Asked of an empty queue, it says what is missing.
                Result verdict = new ProjectQueueComponent().CanEnqueueProjectSlow(row.Queue, project);
                why = verdict.Succeeded ? "This entry cannot be raised further." : Clean(verdict.FormattedMessages, 200);
            }
            return Report(o, row, project, done, before, why);
        }

        private static EngineeringReceiptMsg Report(EngineeringOrderMsg o, Row row, Entity project, int done, float before, string why)
        {
            int spent = Mathf.RoundToInt(before - Money(_world));
            EngineeringReceiptMsg r = EngineeringGate.Answer(o,
                done > 0 ? EngineeringResult.Applied : EngineeringResult.Refused, why);
            r.Units = done;
            r.Spent = spent;
            if (done > 0) { Tell("Guest ordered " + done + " x " + NameOf(project, "a project") + " at " + row.Name + " for $" + spent.ToString("N0") + "."); }
            return r;
        }

        /// <summary>Money is shared, so every order is shown to the host, on screen and in the panel.</summary>
        private static void Tell(string text)
        {
            Notices.Insert(0, text);
            if (Notices.Count > 6) { Notices.RemoveAt(6); }
            Log.Info("engineering: notice " + text);
            try { _world.QueueEvent(new Common.UI.Toasts.ShowToastCommand(text, Common.Constants.DEFAULT_TOAST_LIFETIME)); }
            catch (Exception ex) { Log.Exception("engineering toast", ex); }
        }

        internal static float Money(World w)
        {
            return w.GetPlayer(Xenonauts.XenonautsConstants.Players.XENONAUT).Cash().Value;
        }

        private static int Total(Entity task) { return task.HasQuantity() ? Mathf.RoundToInt(task.Quantity().Maximum) : 1; }

        internal static string CostOf(Entity project)
        {
            var parts = new List<string>();
            // Passed as plain lists: the typed overloads would need an assembly the build does not reference.
            System.Collections.IEnumerable all = project.Prerequisites();
            Type[] skip = { typeof(CustomMessagePrerequisite) };
            foreach (CashPrerequisite cash in EnumerableExtensions.FlattenRecursivelyExcept<CashPrerequisite>(all, skip))
            {
                if (cash.Value > 0f) { parts.Add("$" + cash.Value.ToString("N0")); }
            }
            foreach (ItemsPrerequisite item in EnumerableExtensions.FlattenRecursivelyExcept<ItemsPrerequisite>(all, skip))
            {
                if (item.Consumes && item.Quantity > 0) { parts.Add(item.ToLocalizedString()); }
            }
            return Clean(string.Join(" + ", parts.ToArray()), 120);
        }

        private static string NameOf(Entity e, string otherwise)
        {
            string name = e.HasName() ? Clean(e.Name().value, 60) : "";
            return name.Length > 0 ? name : otherwise;
        }

        private static string Clean(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) { return ""; }
            text = Regex.Replace(text, "<[^>]*>", "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return text.Length > max ? text.Substring(0, max) : text;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) { return false; }
            for (int i = 0; i < a.Length; i++) { if (a[i] != b[i]) { return false; } }
            return true;
        }

        private static bool Send(int peer, NetMessage msg)
        {
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && SendWire(peer, msg.Type, wire);
        }

        private static bool SendWire(int peer, MsgType type, byte[] wire)
        {
            return _runner != null && _runner.Transport != null
                && _runner.Transport.Send(peer, MsgCodec.ChannelFor(type), wire, 0, wire.Length, MsgCodec.DeliveryFor(type));
        }

        // ---- guest ----
        private const float AskAgain = 3f;
        private const int Tries = 5;

        private static EngineeringViewMsg _view;
        private static EngineeringOrderMsg _pending;
        private static long _used;      // no new order until a view covers this one
        private static float _askAt;
        private static int _tries, _shownBase;
        private static string _text;

        /// <summary>What the host offers, or null while it offers nothing.</summary>
        internal static EngineeringViewMsg GuestView
        {
            get { return _view != null && _runner != null && _view.SessionId == _runner.SessionId ? _view : null; }
        }

        internal static string GuestText { get { return _text; } }

        /// <summary>The host carried out the last order.</summary>
        internal static bool GuestDone { get; private set; }

        internal static bool Waiting { get { return _pending != null || (_view != null && _view.LastSequence < _used); } }

        internal static void OnView(EngineeringViewMsg v)
        {
            if (!v.Allowed) { ResetGuest(); return; }
            if (_view == null || _view.Epoch != v.Epoch)
            {
                if (_pending != null) { _text = ProjectRules.Changed; }
                _pending = null;
                _used = 0;
            }
            else if (v.LastSequence < _view.LastSequence) { return; }
            _view = v;
        }

        internal static void OnReceipt(EngineeringReceiptMsg r)
        {
            EngineeringOrderMsg o = _pending;
            if (o == null || r.Epoch != o.Epoch || r.Sequence != o.Sequence) { return; }
            _pending = null;
            if (r.Result != EngineeringResult.NotReady && r.Result != EngineeringResult.OutOfOrder
                && r.Result != EngineeringResult.WrongEpoch && r.Result != EngineeringResult.Reused) { _used = r.Sequence; }
            _text = Explain(o, r);
            GuestDone = r.Result == EngineeringResult.Applied;
            Log.Info("engineering: receipt seq=" + r.Sequence + " " + r.Result + " queued=" + r.Units + " spent=" + r.Spent);
        }

        private static string Explain(EngineeringOrderMsg o, EngineeringReceiptMsg r)
        {
            switch (r.Result)
            {
                case EngineeringResult.Applied:
                    if (o.Action == EngineeringAction.MoveUp) { return "Moved up."; }
                    return "Queued " + r.Units + " for $" + r.Spent.ToString("N0") + "."
                        + (r.Units < o.Units && r.Detail.Length > 0 ? " Then the host's game said: " + r.Detail : "");
                case EngineeringResult.Refused: return "Not possible: " + (r.Detail.Length > 0 ? r.Detail : "the host's game refused.");
                case EngineeringResult.NoEngineers: return "That base has no engineers at work.";
                case EngineeringResult.QueueChanged:
                case EngineeringResult.Unknown: return ProjectRules.Changed;
                default: return "The host could not take the order now. Try again.";
            }
        }

        internal static bool Order(EngineeringAction action, EngineeringBase at, int target, int units)
        {
            EngineeringViewMsg v = GuestView;
            if (Session.SessionClient.HostBusy) { _text = Session.SessionClient.HostBusyText; return false; }
            if (v == null || Waiting || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { return false; }
            var o = new EngineeringOrderMsg
            {
                SessionId = v.SessionId, Epoch = v.Epoch, Sequence = v.LastSequence + 1, Action = action,
                Base = at.Key, Revision = at.Revision, Target = target, Units = units,
            };
            if (!Send(_runner.Transport.ServerPeerId, o)) { return false; }
            _pending = o;
            GuestDone = false;
            _tries = 1;
            _askAt = Time.realtimeSinceStartup + AskAgain;
            _text = "Asking the host...";
            Log.Info("engineering: ordered seq=" + o.Sequence + " " + action + " units=" + units);
            return true;
        }

        // The same order goes out again if no answer came. The host runs it at most once.
        private static void GuestTick(float now)
        {
            if (_pending == null || now < _askAt) { return; }
            if (_pending.SessionId != _runner.SessionId || _tries >= Tries)
            {
                _pending = null;
                _text = "No answer from the host.";
                return;
            }
            _tries++;
            _askAt = now + AskAgain;
            Send(_runner.Transport.ServerPeerId, _pending);
        }

#if X2COOP_PROBES
        internal static EngineeringOrderMsg Last { get { return _pending; } }
        internal static long HostSequence { get { return _gate == null ? -1 : _gate.LastSequence; } }
        internal static void SendRaw(EngineeringOrderMsg o) { Send(_runner.Transport.ServerPeerId, o); }
#endif

        private static void ResetGuest()
        {
            _view = null;
            _pending = null;
            _used = 0;
            _text = null;
        }

        internal static void Reset()
        {
            Drop();
            ResetGuest();
            Notices.Clear();
            _failures = 0;
            _toldLimited = 0;
            _nextScan = 0f;
        }

        // ---- panel ----
        internal static bool PanelVisible()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            return t != null && (t.CurrentRole == NetTransport.Role.Host || GuestView != null);
        }

        internal static void DrawPanel()
        {
            if (_runner.Transport.CurrentRole == NetTransport.Role.Host) { DrawHost(); }
            else { DrawGuest(); }
        }

        private static void DrawHost()
        {
            bool on = GUILayout.Toggle(Allowed, " The guest may order projects with our shared money");
            if (on != Allowed) { Allowed = on; }
            GUILayout.Label(Notices.Count == 0 ? "Only you can cancel a project." : "Only you can cancel a project. Last orders:");
            foreach (string n in Notices) { GUILayout.Label(n); }
        }

        /// <summary>The line of the base on the guest's screens, or null.</summary>
        private static EngineeringBase OnScreen(EngineeringViewMsg v)
        {
            Entity site = Mirror.GuestScreens.ViewBase;
            if (site == null || !site.HasProjectQueues()) { return null; }
            foreach (Entity q in site.ProjectQueues())
            {
                if (q.HasProjectType() && q.ProjectType().Is(ProjectType.Engineering())) { return ProjectRules.BaseOf(v, ProjectClicks.HostId(q)); }
            }
            return null;
        }

        private static void DrawGuest()
        {
            EngineeringViewMsg v = GuestView;
            if (v == null) { return; }
            GUILayout.Label("The host's game decides, and only the host can cancel. " + (_text ?? "Pick a project."));
            EngineeringBase b = Array.Find(v.Bases, x => x.Key == _shownBase) ?? OnScreen(v) ?? (v.Bases.Length > 0 ? v.Bases[0] : null);
            if (b == null) { GUILayout.Label("There is no base yet."); return; }
            _shownBase = b.Key;
            if (v.Bases.Length > 1)
            {
                GUILayout.BeginHorizontal();
                foreach (EngineeringBase x in v.Bases)
                {
                    GUI.enabled = x != b;
                    if (GUILayout.Button(x.Name)) { _shownBase = x.Key; }
                }
                GUILayout.EndHorizontal();
            }
            bool free = !Waiting && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active;
            GUI.enabled = true;
            GUILayout.Label("Queue at " + b.Name + ", " + b.Queue.Length + " of " + b.Capacity
                + (b.Staffed ? "" : ". No engineers are at work here."));
            for (int i = 0; i < b.Queue.Length; i++)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label((i + 1) + ". " + b.Queue[i].Name + "  " + b.Queue[i].Done + "/" + b.Queue[i].Total);
                GUI.enabled = free && i > 0;
                if (GUILayout.Button("Up", GUILayout.Width(40))) { Order(EngineeringAction.MoveUp, b, b.Queue[i].Key, 1); }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
            for (int i = 0; i < v.Items.Length; i++)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(v.Items[i].Name + "  " + v.Items[i].Cost);
                GUI.enabled = free && b.Staffed && b.Can[i] != 0;
                if (GUILayout.Button("+1", GUILayout.Width(40))) { Order(EngineeringAction.Add, b, v.Items[i].Key, 1); }
                if (GUILayout.Button("+5", GUILayout.Width(40))) { Order(EngineeringAction.Add, b, v.Items[i].Key, 5); }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }
        }
    }
}
