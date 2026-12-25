using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Artitas;
using Common.Mechanics.Factions;
using Xenonauts;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;

namespace Chungus.Coop.Game.StrategyCommands.GuestResearch
{
    // Host main thread only. The caller owns the binding and must discard it on reload.
    public sealed class ProjectQueueAuthority : IResearchAuthority
    {
        readonly World world;
        readonly Guid epoch;
        readonly Func<bool> ready, allowed;
        readonly int thread = Thread.CurrentThread.ManagedThreadId;
        long revision;
        int nextKey;
        Frame last;
        bool uncertain;
        // Why the last scan found no usable queue, for the host log. Null when it did.
        public string Blocked { get; private set; }

        sealed class Frame
        {
            internal Entity Queue;
            internal int Capacity;
            internal bool Allowed;
            internal readonly List<Entity> Tasks = new List<Entity>();
            internal readonly List<int> Order = new List<int>();
            internal readonly Dictionary<int,Entity> Projects = new Dictionary<int,Entity>();
            internal readonly HashSet<int> Available = new HashSet<int>();
            internal int Active { get { return Order.Count == 0 ? 0 : Order[0]; } }

            internal bool Same(Frame b)
            {
                return b != null && ReferenceEquals(Queue,b.Queue) && Capacity == b.Capacity &&
                    Allowed == b.Allowed && Order.SequenceEqual(b.Order) && Available.SetEquals(b.Available) &&
                    Tasks.Count == b.Tasks.Count && Tasks.Select((t,i) => ReferenceEquals(t,b.Tasks[i])).All(x => x);
            }
        }

        public static ProjectQueueAuthority Open(World world, Guid epoch, Func<bool> ready, Func<bool> allowed)
        {
            if (typeof(World).Assembly.ManifestModule.ModuleVersionId !=
                new Guid("71688b8e-d69b-4d0e-87f2-9e1fb08cd0d2"))
                throw new NotSupportedException("Unverified game build");
            return new ProjectQueueAuthority(world,epoch,ready,allowed);
        }

        internal ProjectQueueAuthority(World world, Guid epoch, Func<bool> ready, Func<bool> allowed)
        {
            if (world == null || epoch == Guid.Empty || ready == null || allowed == null)
                throw new ArgumentException("Missing host context");
            this.world = world; this.epoch = epoch; this.ready = ready; this.allowed = allowed;
        }

        bool Live(Entity e) { return e != null && !e.IsDisposed && ReferenceEquals(e.World,world); }

        int Key(Frame f, Entity project)
        {
            if (!Live(project) || !project.HasProjectType() ||
                project.ProjectType().value != ProjectType.Research().value) return 0;
            foreach (var row in f.Projects)
            {
                if (ReferenceEquals(row.Value,project)) return row.Key;
                if (row.Value.ID == project.ID) return 0;
            }
            if (last != null)
                foreach (var row in last.Projects)
                    if (ReferenceEquals(row.Value,project))
                    {
                        f.Projects.Add(row.Key,project);
                        return row.Key;
                    }
            int key = checked(++nextKey);
            f.Projects.Add(key,project);
            return key;
        }

        Frame Fail(string why) { Blocked = why; return null; }

        Frame Read()
        {
            Blocked = null;
            if (uncertain) return Fail("last write unconfirmed");
            if (world.Disposed || !world.Initialized || world.IsInIllegalState || world.IsMutationDelayed() || !ready())
                return Fail("host not ready");
            var f = new Frame { Allowed = allowed() };
            // The player owns the one research queue. A base only owns an engineering queue.
            var player = world.GetPlayer(XenonautsConstants.Players.XENONAUT);
            if (!Live(player) || !player.HasProjectQueues()) return Fail("no player queue");
            f.Queue = player.ProjectQueues().Research();
            if (!Live(f.Queue) || !f.Queue.HasProjectQueue()) return Fail("no research queue");
            f.Capacity = f.Queue.HasProjectQueueCapacity() ? f.Queue.ProjectQueueCapacity().value : 0;
            var queue = f.Queue.ProjectQueue();
            if (queue.Count > 512) return Fail("queue too long");
            for (int i=0; i<queue.Count; i++)
            {
                var task = queue[i];
                if (!Live(task) || !task.HasProject()) return Fail("unreadable task");
                int key = Key(f,task.Project().Value);
                if (key == 0 || f.Order.Contains(key)) return Fail("unexpected task");
                f.Tasks.Add(task);
                f.Order.Add(key);
            }
            if (queue.Count > 0 && !ReferenceEquals(queue.ActiveProjectTask(),f.Tasks[0])) return Fail("active task is not first");
            foreach (var project in world.GetSystem<ResearchSystem>().GetAvailableResearchProjects())
            {
                int key = Key(f,project);
                if (key == 0 || !f.Available.Add(key) || f.Available.Count > 512) return Fail("unexpected project");
            }
            return f;
        }

        Frame Refresh()
        {
            Frame f;
            try { f = Read(); }
            catch (Exception ex) { f = Fail(ex.GetType().Name); }
            if (f == null) return null; // keep the last scan, so surviving projects keep their keys
            if (!f.Same(last)) revision = checked(revision + 1);
            last = f;
            return f;
        }

        // For changes originating outside this adapter, including A -> B -> A
        // between scans. The next scan preserves keys for surviving projects.
        public void Invalidate()
        {
            if (Thread.CurrentThread.ManagedThreadId != thread) throw new InvalidOperationException();
            revision = checked(revision + 1);
        }

        // True when a change to this entity can alter the queue or what may be queued.
        public bool Watches(int entityId)
        {
            if (last == null) return false;
            if (last.Queue.ID == entityId) return true;
            foreach (var project in last.Projects.Values) if (project.ID == entityId) return true;
            return false;
        }

        // What the last Inspect saw: queued projects in order, then the ones that can start.
        public List<KeyValuePair<int,Entity>> Catalog()
        {
            var list = new List<KeyValuePair<int,Entity>>();
            if (last == null || !last.Allowed) return list;
            foreach (int key in last.Order) list.Add(new KeyValuePair<int,Entity>(key,last.Projects[key]));
            foreach (int key in last.Available)
                if (!last.Order.Contains(key)) list.Add(new KeyValuePair<int,Entity>(key,last.Projects[key]));
            return list;
        }

        // Local lookup only. Resolve host project entities into opaque keys.
        public int ProjectKey(Entity project)
        {
            if (Thread.CurrentThread.ManagedThreadId != thread) return 0;
            var f = Refresh();
            if (f != null && f.Allowed)
                foreach (var row in f.Projects)
                    if (ReferenceEquals(row.Value,project)) return row.Key;
            return 0;
        }

        public View Inspect(int target)
        {
            if (Thread.CurrentThread.ManagedThreadId != thread) return default(View);
            var f = Refresh();
            if (f == null) return default(View);
            return new View { Ready=true, Permitted=f.Allowed, Revision=revision, Active=f.Active,
                Known=f.Projects.ContainsKey(target), Available=f.Available.Contains(target) || f.Order.Contains(target) };
        }

        public Decision TryTransition(Request r, out long confirmedRevision)
        {
            confirmedRevision = 0;
            if (Thread.CurrentThread.ManagedThreadId != thread || uncertain) return Decision.NotReady;
            if (!r.Valid() || r.Epoch != epoch) return Decision.NativeRejected;
            var f = Refresh();
            if (f == null) return Decision.NotReady;
            if (!f.Allowed) return Decision.Forbidden;
            confirmedRevision = revision;
            if (revision != r.Revision) return Decision.StaleRevision;
            if (r.ExpectedActive != f.Active) return Decision.ActiveChanged;
            Entity project;
            if (r.Target == f.Active || !f.Projects.TryGetValue(r.Target,out project)) return Decision.Unavailable;

            var tasks = new List<Entity>(f.Tasks);
            int index = f.Order.IndexOf(r.Target);
            bool attempted = false;
            try
            {
                if (index < 0)
                {
                    // 7.29.0 holds one research project. Its own screen changes it by cancelling the
                    // current one, which loses that project's progress, so this does the same.
                    bool replace = f.Capacity == 1 && tasks.Count == 1;
                    if (!f.Available.Contains(r.Target) || (!replace && f.Capacity <= tasks.Count) || tasks.Count >= 512)
                        return Decision.Unavailable;
                    if (replace && !f.Projects[f.Active].ProjectMeta().Has(ProjectMetaComponent.Type.Cancellable))
                        return Decision.NotCancellable;
                    // Asked of an empty queue, the game checks everything except the occupied slot.
                    var asked = replace ? new ProjectQueueComponent() : f.Queue.ProjectQueue();
                    var verdict = asked.CanEnqueueProjectSlow(f.Queue,project);
                    if (!verdict.Succeeded) return Decision.NativeRejected;
                    if (verdict.HasWarnings) return Decision.NativeWarning;
                    var check = Refresh();
                    if (check == null) return Decision.NotReady;
                    if (!check.Allowed) return Decision.Forbidden;
                    if (revision != r.Revision) { confirmedRevision = revision; return Decision.StaleRevision; }
                    attempted = true;
                    if (replace)
                    {
                        f.Queue.ProjectQueue().DequeueProject(f.Queue,tasks[0]);
                        tasks.Clear();
                        var emptied = Refresh();
                        if (emptied == null || !emptied.Allowed || emptied.Tasks.Count != 0) return Uncertain(out confirmedRevision);
                    }
                    Entity added = f.Queue.ProjectQueue().EnqueueProject(f.Queue,project);
                    var appended = Refresh();
                    if (added == null && !replace && appended != null && appended.Same(f)) return Decision.NativeRejected;
                    index = tasks.Count;
                    tasks.Add(added);
                    if (!Matches(appended,f.Queue,tasks,index,r.Target)) return Uncertain(out confirmedRevision);
                }
                if (index > 0)
                {
                    // Copy the task list. Never remove a task from the live queue.
                    var chosen = tasks[index];
                    tasks.RemoveAt(index);
                    tasks.Insert(0,chosen);
                    attempted = true;
                    f.Queue.AddProjectQueue(tasks.ToArray());
                }
                var after = Refresh();
                if (!Matches(after,f.Queue,tasks,0,r.Target) || revision <= r.Revision)
                    return Uncertain(out confirmedRevision);
                confirmedRevision = revision;
                return Decision.Applied;
            }
            catch (Exception ex)
            {
                Fail(ex.GetType().Name + ": " + ex.Message);
                if (attempted) return Uncertain(out confirmedRevision);
                return Decision.NotReady;
            }
        }

        static bool Matches(Frame f, Entity queue, List<Entity> expected, int index, int key)
        {
            if (f == null || !f.Allowed || !ReferenceEquals(queue,f.Queue) ||
                f.Tasks.Count != expected.Count || f.Order[index] != key) return false;
            for (int i=0; i<expected.Count; i++)
                if (!ReferenceEquals(expected[i],f.Tasks[i])) return false;
            return true;
        }

        Decision Uncertain(out long rev)
        {
            rev = 0;
            uncertain = true;
            return Decision.Indeterminate;
        }
    }
}
