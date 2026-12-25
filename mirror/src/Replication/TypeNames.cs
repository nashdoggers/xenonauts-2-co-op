// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace X2Coop.Replication
{
    /// <summary>
    /// Text such as "effects.[0].Value" looks like a type name. The serializer's own lookup only
    /// answers "no such type" after reading every type in every loaded DLL: 200 to 700 ms per text,
    /// 2 to 3 s for the first save a guest gets. Nearly all such text starts with a word that is no
    /// namespace at all, so a list of the first words of all namespaces answers it at once.
    /// The list is built once, off the main thread, and follows DLLs that load later.
    /// </summary>
    internal static class TypeNames
    {
        private static readonly object Gate = new object();
        private static readonly HashSet<string> Roots = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<Assembly> Unread = new List<Assembly>(); // these are asked by name instead
        private static readonly Queue<Assembly> Waiting = new Queue<Assembly>();
        private static bool _started;

        /// <summary>Build the list now, on a thread of its own.</summary>
        internal static void Warm()
        {
            try
            {
                new Thread(() => { try { Refresh(); TypeGate.Warm(); } catch { } }) { IsBackground = true, Name = "x2coop type names" }.Start();
            }
            catch { } // the first question builds it instead
        }

        /// <summary>False only when no loaded type can have this full name.</summary>
        internal static bool MayExist(string name)
        {
            int dot = name.IndexOf('.');
            if (dot <= 0) { return true; }
            string root = name.Substring(0, dot);
            lock (Gate)
            {
                Refresh();
                if (Roots.Contains(root)) { return true; }
                foreach (Assembly a in Unread)
                {
                    try { if (a.GetType(name, false) != null) { return true; } }
                    catch { }
                }
                return false;
            }
        }

        /// <summary>
        /// The type this text names, or null. Same answer as fsTypeCache.GetType without its last step,
        /// which compares the text with the full name of every type there is. That step can not find a
        /// type the DLLs did not find by name, and never one with type arguments.
        /// </summary>
        internal static Type Find(string name)
        {
            if (!MayExist(name)) { return null; }
            Type t;
            lock (Found) { if (Found.TryGetValue(name, out t)) { return t; } }
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                t = a.GetType(name, false);
                if (t != null) { break; }
            }
            lock (Found) { if (Found.Count < 8192) { Found[name] = t; } }
            return t;
        }

        private static readonly Dictionary<string, Type> Found = new Dictionary<string, Type>(StringComparer.Ordinal);

        private static void Refresh()
        {
            lock (Gate)
            {
                if (!_started)
                {
                    _started = true;
                    AppDomain.CurrentDomain.AssemblyLoad += (s, e) => { lock (Waiting) { Waiting.Enqueue(e.LoadedAssembly); } };
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies()) { lock (Waiting) { Waiting.Enqueue(a); } }
                }
                while (true)
                {
                    Assembly next;
                    lock (Waiting)
                    {
                        if (Waiting.Count == 0) { return; }
                        next = Waiting.Dequeue();
                    }
                    Read(next);
                }
            }
        }

        private static void Read(Assembly a)
        {
            Type[] types;
            try { types = a.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; Unread.Add(a); }
            catch { Unread.Add(a); return; }
            string last = null;
            bool whole = true;
            foreach (Type t in types)
            {
                string ns = null;
                try { ns = t != null && t.FullName != null ? t.Namespace : null; } // the runtime keeps full names, so the game's own search is faster too
                catch { whole = false; }
                if (string.IsNullOrEmpty(ns) || ns == last) { continue; }
                last = ns;
                int dot = ns.IndexOf('.');
                Roots.Add(dot < 0 ? ns : ns.Substring(0, dot));
            }
            if (!whole && !Unread.Contains(a)) { Unread.Add(a); }
        }
    }
}
