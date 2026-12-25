// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using FullSerializer;
using FullSerializer.Internal;
using X2Coop.Session;

namespace X2Coop.Replication
{
    /// <summary>
    /// Which types data from the host may name. The game's serializer creates any loaded .NET type
    /// that fits the field, so the guest only accepts the game's own data types, types in the
    /// game's save index, and plain values and collections of those. Names are resolved the way
    /// the serializer resolves them; resolving creates nothing.
    /// </summary>
    internal static class TypeGate
    {
        /// <summary>Types data must never create, even when the game's own save index lists them.</summary>
        private static readonly HashSet<string> Never = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Delegate", "System.Reflection.MemberInfo", "System.MarshalByRefObject", "System.Attribute",
            "System.Exception", "System.WeakReference", "System.IDisposable", "UnityEngine.Object",
            // These name files anywhere on the disk. The guest builds the one it needs itself.
            "Common.Content.Descriptors.FileDescriptor", "Common.Content.FileDirectoryDescriptor",
            "Common.Content.AssetDirectoryDescriptor",
        };

        private static readonly HashSet<string> Roots = new HashSet<string>(StringComparer.Ordinal)
        {
            "Artitas", "Common", "Xenonauts", "Strategy", "GroundCombat", "AirCombat", "HawkWorks", "Code",
        };

        private static readonly HashSet<string> Plain = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Object", "System.String", "System.Decimal", "System.DateTime", "System.TimeSpan", "System.Guid",
            "System.Type", "System.RuntimeType", "System.MonoType", "System.Nullable`1", "System.Collections.BitArray",
        };

        private const int CacheMax = 8192;
        private static readonly Dictionary<Type, bool> _types = new Dictionary<Type, bool>();
        private static readonly Dictionary<string, bool> _values = new Dictionary<string, bool>(StringComparer.Ordinal);

        /// <summary>The save index, replaced in tests.</summary>
        internal static Func<Type, bool> Indexed = t =>
        {
            string key;
            fsITypeKeyIndex index = fsGlobalConfig.TypeKeyIndex;
            return index != null && index.TryGetKey(t, out key);
        };

        /// <summary>May data create this type?</summary>
        internal static bool Allowed(Type t)
        {
            if (t == null) { return false; }
            bool ok;
            lock (_types) { if (_types.TryGetValue(t, out ok)) { return ok; } }
            try { ok = Decide(t); }
            catch { ok = false; }
            lock (_types) { if (_types.Count < CacheMax) { _types[t] = ok; } }
            return ok;
        }

        private static bool Decide(Type t)
        {
            if (t.IsArray) { return Allowed(t.GetElementType()); }
            if (t.IsPointer || t.IsByRef || t.IsGenericParameter || t.ContainsGenericParameters) { return false; }
            Type def = t.IsGenericType ? t.GetGenericTypeDefinition() : t;
            string name = def.FullName ?? string.Empty;
            bool game = t.Assembly == typeof(Artitas.World).Assembly && Roots.Contains(Root(name));
            if (t.IsGenericType)
            {
                // AssetReference<Sprite> only names an asset; List<Sprite> would create one.
                foreach (Type a in t.GetGenericArguments())
                {
                    if (!Allowed(a) && !(game && IsUnity(a))) { return false; }
                }
            }
            if (Plain.Contains(name) || t.IsPrimitive) { return true; }
            for (Type b = t; b != null; b = b.BaseType) { if (Never.Contains(b.FullName ?? string.Empty)) { return false; } }
            foreach (Type i in t.GetInterfaces()) { if (Never.Contains(i.FullName ?? string.Empty)) { return false; } }
            if (game) { return true; }
            if (t.IsValueType && IsUnity(t)) { return true; }              // Vector2, Color, ...
            if (t.IsGenericType && name.StartsWith("System.Collections.Generic.", StringComparison.Ordinal)) { return true; }
            return Indexed(t);
        }

        private static bool IsUnity(Type t) { return t.Assembly.GetName().Name.StartsWith("UnityEngine", StringComparison.Ordinal); }

        private static string Root(string fullName)
        {
            int dot = fullName.IndexOf('.');
            return dot < 0 ? string.Empty : fullName.Substring(0, dot);
        }

        /// <summary>May an op put this component type on an entity? <paramref name="excluded"/>: the game never saves it.</summary>
        internal static bool Component(Type t, bool excluded)
        {
            return t != null && !excluded && !t.IsAbstract && typeof(Artitas.IComponent).IsAssignableFrom(t) && Allowed(t);
        }

        private static bool NameAllowed(string name) { return Allowed(fsTypeCache.GetType(name)); }

        private static bool KeyAllowed(string key)
        {
            Type t;
            fsITypeKeyIndex index = fsGlobalConfig.TypeKeyIndex;
            return index != null && index.TryGetTypeFromKey(key, out t) && Allowed(t);
        }

        /// <summary>A string that names a loaded type is stored as a type; text that names none is just text.</summary>
        private static bool ValueAllowed(string value)
        {
            bool ok;
            if (_values.TryGetValue(value, out ok)) { return ok; }
            Type t = null;
            try { t = TypeNames.Find(value); } catch { }
            ok = t == null || Allowed(t) || IsUnity(t) || OpenGameType(t);
            if (_values.Count < CacheMax) { _values[value] = ok; }
            return ok;
        }

        /// <summary>Look up the game's component types before a save needs them. Not on the main thread.</summary>
        internal static void Warm()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int n = 0;
            foreach (Type t in typeof(Artitas.World).Assembly.GetTypes())
            {
                if (t.IsAbstract || t.ContainsGenericParameters || !typeof(Artitas.IComponent).IsAssignableFrom(t)) { continue; }
                fsTypeCache.GetType(t.FullName);
                Allowed(t);
                n++;
            }
            Log.Info("type gate: " + n + " component types looked up ahead in " + watch.ElapsedMilliseconds + " ms");
        }

        /// <summary>
        /// A battle world lists the game's own StaticGroup&lt;T&gt; without its T among its component types. Only a
        /// stored value may name such a type (never "$type"): nothing can be created from one.
        /// </summary>
        internal static bool OpenGameType(Type t)
        {
            return t.IsGenericTypeDefinition && t.Assembly == typeof(Artitas.World).Assembly
                && typeof(Artitas.IComponent).IsAssignableFrom(t) && Roots.Contains(Root(t.FullName ?? string.Empty));
        }

        private static bool ComponentNameAllowed(string name)
        {
            Type t = fsTypeCache.GetType(name);
            return t == null || (typeof(Artitas.IComponent).IsAssignableFrom(t) && Allowed(t)); // an unknown name is never created
        }

        /// <summary>
        /// Stored calls bind to a static method by name. The game's missions only store calls to its
        /// own strategy code, which works on entities. A battle also stores a running mind control, the
        /// only ground combat ability the game saves. Nothing else may be named.
        /// </summary>
        internal static bool MethodOwner(Type t)
        {
            string n = t != null ? t.FullName ?? string.Empty : string.Empty;
            return t != null && t.Assembly == typeof(Artitas.World).Assembly && n.IndexOf(".UI.", StringComparison.Ordinal) < 0
                && (n.StartsWith("Strategy.", StringComparison.Ordinal) || n.StartsWith("Xenonauts.Strategy.", StringComparison.Ordinal)
                    || n == "Xenonauts.GroundCombat.Abilities.MindControlAbility");
        }

        private static bool MethodAllowed(string name) { return MethodOwner(fsTypeCache.GetType(name)); }

        internal static SaveGate Gate()
        {
            return new SaveGate(NameAllowed, KeyAllowed, ComponentNameAllowed, ValueAllowed, MethodAllowed);
        }
    }
}
