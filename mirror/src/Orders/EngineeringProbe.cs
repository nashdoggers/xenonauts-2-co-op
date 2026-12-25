#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.Text;
using Artitas;
using Common.Mechanics.Factions;
using X2Coop.Net;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Data.EntitySelectors;
using Xenonauts.Strategy.Factories;
using Xenonauts.Strategy.Systems;
using States = Common.Components.UnlockedStateMachineComponent.States;
using Triggers = Common.Components.UnlockedStateMachineComponent.Triggers;

namespace X2Coop.Orders
{
    /// <summary>
    /// -x2coop.autoEngineering=&lt;ms&gt; on the guest: one step every ms. Orders one unit, repeats the
    /// identical order, orders another project, moves it up, reuses a sequence number, uses an old
    /// revision, orders without money, then sends a flood. Both sides log money and materials
    /// whenever they change (-x2coop.engineeringWatch=1 or autoEngineering).
    /// </summary>
    internal static class EngineeringProbe
    {
        private static float _next, _nextWatch, _nextStock;
        private static int _step;
        private static readonly List<Entity> Opened = new List<Entity>();

        // -x2coop.engineeringStock=1 on the host. A fresh campaign offers only aircraft, which need a free
        // hangar. So: pay the cost of up to three stackable projects into the first base three times over
        // (the game's own refund), unlock them and keep them unlocked. After four orders, empty the bank (=2: never).
        private static void Supply()
        {
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null || Session.SessionHost.GuestPeerId < 0 || EngineeringLink.HostSequence < 0) { return; }
            foreach (Entity p in Opened)
            {
                if (p.IsInUnlockedStateMachine(States.Locked)) { p.TriggerUnlockedStateMachine(Triggers.Unlock); Log.Info("dev: engineering unlocked again " + p.Name().value); }
            }
            if (DebugSettings.GetInt("engineeringStock", 0) == 1 && EngineeringLink.HostSequence >= 4 && EngineeringLink.Money(w) > 2f)
            {
                Log.Info("dev: engineering bank emptied");
                w.GetPlayer(Xenonauts.XenonautsConstants.Players.XENONAUT).DeltaCash(1f - EngineeringLink.Money(w));
            }
            if (Opened.Count > 0) { return; }
            foreach (Entity b in w.GetSystem<GeoBaseSystem>().GetAliveGeoBases())
            {
                Entity q = b.ProjectQueues().Engineering();
                foreach (bool materials in new[] { true, false })
                {
                    foreach (Entity p in w.FindAllEntitiesMatching(StrategyArchetypes.EngineeringProject.Matcher))
                    {
                        if (Opened.Count >= (materials ? 2 : 3) || Opened.Contains(p) || !p.IsInUnlockedStateMachine(States.Locked)
                            || !p.ProjectMeta().Has(ProjectMetaComponent.Type.Stackable)) { continue; }
                        string cost = EngineeringLink.CostOf(p);
                        if (!cost.StartsWith("$") || cost.Contains("+") != materials) { continue; }
                        if (materials)
                        {
                            object needs = p.Prerequisites();
                            Native(typeof(MyOneSelector), "Set", typeof(MyGeoBaseSelector)).Invoke(null, new[] { needs, b });
                            for (int i = 0; i < 3; i++) { Native(typeof(PrerequisiteExtensions), "Credit", typeof(Entity)).Invoke(null, new[] { needs, b }); }
                            Native(typeof(MyOneSelector), "Set", typeof(MyGeoBaseSelector)).Invoke(null, new[] { needs, null });
                        }
                        if (!q.ProjectQueue().CanEnqueueProjectFast(q, p)) { continue; }
                        p.TriggerUnlockedStateMachine(Triggers.Unlock);
                        Opened.Add(p);
                        Log.Info("dev: engineering unlocked " + p.Name().value + " (" + cost + ")");
                    }
                }
                break;
            }
        }

        private static string _seen;
        private static EngineeringOrderMsg _first;

        // By reflection: naming these overloads needs an assembly the build does not reference.
        private static System.Reflection.MethodInfo Native(Type type, string name, Type arg)
        {
            foreach (System.Reflection.MethodInfo m in type.GetMethods())
            {
                if (m.Name == name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 2
                    && m.GetParameters()[0].ParameterType.ToString().Contains("IEnumerable`1[Xenonauts.Strategy.Data.IPrerequisite]"))
                {
                    return m.MakeGenericMethod(arg);
                }
            }
            throw new MissingMethodException(type.Name, name);
        }

        internal static void Tick(Runtime.Runner runner, float now)
        {
            int ms = DebugSettings.GetInt("autoEngineering", 0);
            bool stock = DebugSettings.GetInt("engineeringStock", 0) != 0;
            if (ms <= 0 && !stock && DebugSettings.GetInt("engineeringWatch", 0) == 0) { return; }
            try
            {
                if (stock && now >= _nextStock) { _nextStock = now + 0.5f; Supply(); }
                if (now >= _nextWatch) { _nextWatch = now + 0.5f; Watch(); }
                if (ms > 0) { Step(runner, now, ms / 1000f); }
            }
            catch (Exception ex) { Log.Exception("engineering probe", ex); _next = now + 5f; }
        }

        private static void Watch()
        {
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null || !w.Initialized || w.Disposed) { return; }
            var s = new StringBuilder("dev: engineering money=" + EngineeringLink.Money(w).ToString("0"));
            foreach (Entity b in w.GetSystem<GeoBaseSystem>().GetAliveGeoBases())
            {
                s.Append(" | e").Append(b.ID).Append(' ').Append(Stock(w, b));
                if (!b.HasProjectQueues()) { continue; }
                foreach (Entity q in b.ProjectQueues())
                {
                    if (!q.HasProjectQueue() || !q.ProjectType().Is(Xenonauts.Strategy.Components.ProjectType.Engineering())) { continue; }
                    s.Append(" queue=[");
                    foreach (Entity t in q.ProjectQueue())
                    {
                        s.Append(t.ID).Append(':').Append(t.Project().Value.Name().value).Append('x').Append(t.Quantity().Maximum).Append(' ');
                    }
                    s.Append(']');
                }
            }
            string now = s.ToString();
            if (now == _seen) { return; }
            _seen = now;
            Log.Info(now);
        }

        /// <summary>Everything in a base's stores: "Alien Alloys=20, ..." for the materials, and one sum over all items.</summary>
        private static string Stock(World w, Entity b)
        {
            var s = new StringBuilder();
            float all = 0f;
            int kinds = 0;
            foreach (Entity i in w.FindAllEntitiesMatching(Xenonauts.Strategy.Factories.StrategyArchetypes.Items.Matcher))
            {
                if (!i.HasCarrier() || i.Carrier().Value != b || !i.HasQuantity()) { continue; }
                all += i.Quantity().Value;
                kinds++;
                string n = i.HasName() ? i.Name().value : "";
                if (n.IndexOf("allo", StringComparison.OrdinalIgnoreCase) >= 0
                    || n.IndexOf("alenium", StringComparison.OrdinalIgnoreCase) >= 0) { s.Append(n).Append('=').Append(i.Quantity().Value).Append(' '); }
            }
            return s + "items=" + kinds + " sum=" + all;
        }

        private static void Step(Runtime.Runner runner, float now, float gap)
        {
            EngineeringViewMsg v = EngineeringLink.GuestView;
            if (v == null || v.Bases.Length == 0 || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { _next = now + gap; return; }
            if (now < _next || EngineeringLink.Waiting) { return; }
            _next = now + gap;
            EngineeringBase b = Array.Find(v.Bases, x => x.Staffed) ?? v.Bases[0];
            switch (_step)
            {
                case 0:
                    if (Array.IndexOf(b.Can, (byte)1) < 0) { return; } // nothing can be ordered yet
                    foreach (EngineeringBase x in v.Bases)
                    {
                        Log.Info("dev: engineering base " + x.Name + " staffed=" + x.Staffed + " queue=" + x.Queue.Length + "/" + x.Capacity);
                    }
                    for (int i = 0; i < v.Items.Length; i++)
                    {
                        Log.Info("dev: engineering item " + v.Items[i].Name + " (" + v.Items[i].Cost + ") can=" + b.Can[i]);
                    }
                    break;
                case 1: Say("one unit", Pick(v, b, 0)); EngineeringLink.Order(EngineeringAction.Add, b, Pick(v, b, 0), 1); _first = EngineeringLink.Last; break;
                case 2: // the same order again, twice: same answer, nothing more spent
                    Say("identical repeat x2", _first.Target);
                    EngineeringLink.SendRaw(_first); EngineeringLink.SendRaw(_first);
                    break;
                case 3: Say("another project x5", Pick(v, b, 1)); EngineeringLink.Order(EngineeringAction.Add, b, Pick(v, b, 1), 5); break;
                case 4:
                    if (b.Queue.Length < 2) { Log.Warn("dev: engineering queue too short to move"); break; }
                    Say("move up", b.Queue[b.Queue.Length - 1].Key);
                    EngineeringLink.Order(EngineeringAction.MoveUp, b, b.Queue[b.Queue.Length - 1].Key, 1);
                    break;
                case 5: // a used sequence number for a different order
                    Say("reused sequence", _first.Target);
                    EngineeringLink.SendRaw(new EngineeringOrderMsg
                    {
                        SessionId = v.SessionId, Epoch = v.Epoch, Sequence = v.LastSequence, Action = EngineeringAction.Add,
                        Base = b.Key, Revision = b.Revision, Target = _first.Target, Units = 3,
                    });
                    break;
                case 6: // an old revision with a fresh sequence number
                    Say("old revision", _first.Target);
                    EngineeringLink.SendRaw(new EngineeringOrderMsg
                    {
                        SessionId = v.SessionId, Epoch = v.Epoch, Sequence = v.LastSequence + 1, Action = EngineeringAction.Add,
                        Base = b.Key, Revision = b.Revision - 1, Target = _first.Target, Units = 1,
                    });
                    break;
                case 7: // the host's bank is empty by now
                    Say("no money", _first.Target);
                    EngineeringLink.Order(EngineeringAction.Add, b, _first.Target, 1);
                    break;
                case 8:
                    Say("flood of 12", _first.Target);
                    for (int i = 1; i <= 12; i++)
                    {
                        EngineeringLink.SendRaw(new EngineeringOrderMsg
                        {
                            SessionId = v.SessionId, Epoch = v.Epoch, Sequence = v.LastSequence + i, Action = EngineeringAction.MoveUp,
                            Base = b.Key, Revision = b.Revision, Target = -1, Units = 1,
                        });
                    }
                    break;
                default: return;
            }
            _step++;
        }

        private static void Say(string what, int key) { Log.Info("dev: engineering step " + _step + " " + what + " key=" + key); }

        // Prefers projects that also cost materials.
        private static int Pick(EngineeringViewMsg v, EngineeringBase b, int skip)
        {
            int any = 0;
            foreach (bool materials in new[] { true, false })
            {
                for (int i = 0; i < v.Items.Length; i++)
                {
                    if (b.Can[i] == 0 || v.Items[i].Cost.Contains("+") != materials) { continue; }
                    any = v.Items[i].Key;
                    if (skip-- <= 0) { return any; }
                }
            }
            return any;
        }
    }
}
#endif
