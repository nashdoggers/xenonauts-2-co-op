// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using FullSerializer;

namespace X2Coop.Session
{
    /// <summary>
    /// Reads a save the host sent BEFORE the game loads it, and refuses anything a real save
    /// never holds. The game's loader creates whatever type a save names, so without this a
    /// hostile host could pick the types. Nothing here creates an object or resolves a type
    /// itself: names go to the rules the caller passes in (Replication.TypeGate in the game).
    ///
    /// The world is stored as base64(gzip(Odin binary)) of a plain data tree, so it is read as a
    /// flat stream of entries: no recursion, and no memory beyond the longest string.
    /// </summary>
    internal sealed class SaveGate
    {
        internal const int MaxOuterBytes = 128 * 1024 * 1024;  // real saves: under 1 MB
        internal const long MaxWorldBytes = 128L * 1024 * 1024; // real worlds: 4 MB at the start of a campaign
        internal const int MaxDepth = 200;                     // the game reads the tree recursively; real worlds stay under 20
        private const int MaxStringBytes = 16 * 1024 * 1024;

        private readonly Func<string, bool> _typeName, _typeKey, _component, _typeValue, _method;
        private string _why;

        /// <summary>Null when the text is not JSON. The game's parser can not run in the test host, so tests replace it.</summary>
        internal static Func<string, fsData> Parse = s =>
        {
            fsData d;
            return fsJsonParser.Parse(s, out d).Failed ? null : d;
        };

        /// <param name="typeName">May a "$type" name this type?</param>
        /// <param name="typeKey">May a "$t" use this key?</param>
        /// <param name="component">May the world hold components of this type?</param>
        /// <param name="typeValue">May a stored value name this type? (Text that names no type is fine.)</param>
        /// <param name="method">May the save store a call to a static method of this type?</param>
        internal SaveGate(Func<string, bool> typeName, Func<string, bool> typeKey, Func<string, bool> component, Func<string, bool> typeValue,
            Func<string, bool> method)
        {
            _typeName = typeName;
            _typeKey = typeKey;
            _component = component;
            _typeValue = typeValue;
            _method = method;
        }

        /// <summary>Null when the save may be loaded, else the reason it may not.</summary>
        internal string Check(byte[] file)
        {
            _why = null;
            try
            {
                fsData outer = Parse(OuterText(file));
                if (outer == null || !outer.IsDictionary)
                {
                    return "not a save file";
                }
                fsData asset;
                fsData world = null;
                if (!outer.AsDictionary.TryGetValue("asset", out asset) || !asset.IsDictionary
                    || !asset.AsDictionary.TryGetValue("worldData", out world) || !world.IsString)
                {
                    return "no world data"; // the inline form is never written by a 7.29 host
                }
                string packed = world.AsString;
                asset.AsDictionary["worldData"] = new fsData(string.Empty);
                if (!Tree(outer, 0)) { return _why; }
                using (var raw = new MemoryStream(Convert.FromBase64String(packed), false))
                using (var zip = new BufferedStream(new GZipStream(raw, CompressionMode.Decompress), 65536))
                {
                    return World(zip) ? null : _why;
                }
            }
            catch (Exception ex) { return "unreadable: " + ex.GetType().Name; }
        }

        /// <summary>The same check for one component payload.</summary>
        internal string CheckTree(fsData data)
        {
            _why = null;
            if (data == null) { return "nothing"; }
            return (data.IsString ? Text(null, data.AsString) : Tree(data, 0)) ? null : _why;
        }

        private static string OuterText(byte[] file)
        {
            if (file == null || file.Length < 4) { throw new InvalidDataException(); }
            bool gzip = file[0] == 0x1f && file[1] == 0x8b;
            bool zlib = (file[0] & 0x0f) == 8 && ((file[0] << 8) | file[1]) % 31 == 0;
            if (!gzip && !zlib) { return new UTF8Encoding(false, true).GetString(file).TrimStart('\uFEFF'); }
            using (var raw = new MemoryStream(file, zlib ? 2 : 0, file.Length - (zlib ? 2 : 0), false))
            using (Stream s = zlib ? (Stream)new DeflateStream(raw, CompressionMode.Decompress) : new GZipStream(raw, CompressionMode.Decompress))
            using (var text = new MemoryStream())
            {
                var buf = new byte[65536];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (text.Length + n > MaxOuterBytes) { throw new InvalidDataException(); }
                    text.Write(buf, 0, n);
                }
                return new UTF8Encoding(false, true).GetString(text.GetBuffer(), 0, (int)text.Length).TrimStart('\uFEFF');
            }
        }

        private bool Refuse(string why) { _why = _why ?? why; return false; }

        /// <summary>One named string anywhere in the save.</summary>
        private bool Text(string name, string value)
        {
            if (name == "$type") { return _typeName(value) || Refuse("type " + Short(value)); }
            // An active mission stores calls to the game's own mission code.
            if (name == "MethodType") { return _method(value) || Refuse("stored method of " + Short(value)); }
            if (name == "$t") { return _typeKey(value) || Refuse("type key " + Short(value)); }
            if (LooksLikeType(value) && !_typeValue(value)) { return Refuse("stored type " + Short(value)); }
            return !LeavesFolder(name, value) || Refuse("path outside the game in " + Short(name));
        }

        private static bool NamesType(string name) { return name == "$type" || name == "$t" || name == "MethodType"; }

        private bool Tree(fsData d, int depth)
        {
            if (depth > MaxDepth) { return Refuse("nested too deeply"); }
            if (d.IsDictionary)
            {
                foreach (KeyValuePair<string, fsData> kv in d.AsDictionary)
                {
                    if (kv.Value.IsString ? !Text(kv.Key, kv.Value.AsString)
                        : NamesType(kv.Key) ? !Refuse("type is not text") : !Tree(kv.Value, depth + 1)) { return false; }
                }
            }
            else if (d.IsList)
            {
                foreach (fsData x in d.AsList)
                {
                    if (x.IsString ? !Text(null, x.AsString) : !Tree(x, depth + 1)) { return false; }
                }
            }
            return true;
        }

        /// <summary>"Name.Space.Type", with or without a generic or assembly part.</summary>
        internal static bool LooksLikeType(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 1024 || !(char.IsLetter(s[0]) || s[0] == '_')) { return false; }
            bool dot = false;
            foreach (char c in s)
            {
                if (c == '.') { dot = true; continue; }
                if (c == '[' || c == ',' || c == (char)96) { break; }
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '+') { return false; }
            }
            return dot;
        }

        /// <summary>
        /// True for a path that is rooted, on a network share, or climbs out with "..". Asset
        /// references are stored as "ST-::-item/x.json". Other text may be base64, which can start
        /// with a slash.
        /// </summary>
        internal static bool LeavesFolder(string name, string s)
        {
            if (string.IsNullOrEmpty(s)) { return false; }
            if (s == ".." || s.IndexOf("../", StringComparison.Ordinal) >= 0 || s.IndexOf("..\\", StringComparison.Ordinal) >= 0
                || s.IndexOf("\\\\", StringComparison.Ordinal) >= 0
                || s.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) { return true; }
            for (int i = s.IndexOf(':'); i > 0 && i < s.Length - 1; i = s.IndexOf(':', i + 1))
            {
                if ((s[i + 1] == '\\' || s[i + 1] == '/')
                    && char.IsLetter(s[i - 1]) && (i == 1 || !char.IsLetterOrDigit(s[i - 2]))) { return true; }
            }
            int sep = s.LastIndexOf("-::-", StringComparison.Ordinal);
            bool path = sep >= 0 || (name != null && name.EndsWith("path", StringComparison.OrdinalIgnoreCase));
            int at = sep >= 0 ? sep + 4 : 0;
            return path && at < s.Length && (s[at] == '/' || s[at] == '\\' || (at + 1 < s.Length && s[at + 1] == ':'));
        }

        private static string Short(string s) { return s == null ? "a list" : s.Length > 120 ? s.Substring(0, 120) : s; }

        // ------------------------------------------------------------------
        // Odin binary entries. Only the ones the game's fsData writer produces are accepted.
        // ------------------------------------------------------------------

        private Stream _in;
        private long _read;
        private readonly byte[] _b = new byte[8];

        internal bool World(Stream s)
        {
            _in = s;
            _read = 0;
            var types = new Dictionary<int, char>(); // stream type id -> d(ictionary) l(ist) v(alue)
            var open = new Stack<char>();            // d, l, v as above; a = the array inside a list
            var names = new Stack<string>();
            int components = 0;                      // depth of the open ComponentIDs table, 0 = not in it
            while (true)
            {
                int e = _in.ReadByte();
                if (e < 0 || e == 49) { return open.Count == 0 || Refuse("cut short"); }
                if (++_read > MaxWorldBytes) { return Refuse("world too large"); }
                bool named = false;
                switch (e)
                {
                    case 1: case 3: case 27: case 31: case 33: case 39: case 43: case 45: named = true; break;
                }
                string name = named ? String() : null;
                if (e != 39 && NamesType(name)) { return Refuse("type is not text"); }
                if (components != 0 && open.Count == components && named && !_component(name)) { return Refuse("component " + Short(name)); }
                switch (e)
                {
                    case 1: case 2: case 3: case 4:
                        char kind = NodeType(types);
                        if (kind == '\0') { return Refuse("unexpected node type"); }
                        if (e <= 2) { Int(); } // node id
                        if (open.Count >= MaxDepth) { return Refuse("nested too deeply"); }
                        open.Push(kind);
                        names.Push(name);
                        if (components == 0 && name == "ComponentIDs") { components = open.Count; }
                        break;
                    case 5:
                        if (open.Count == 0 || open.Peek() == 'a') { return Refuse("unbalanced"); }
                        if (components == open.Count) { components = 0; }
                        open.Pop();
                        names.Pop();
                        break;
                    case 6:
                        Long();
                        if (open.Count >= MaxDepth) { return Refuse("nested too deeply"); }
                        open.Push('a');
                        names.Push(null);
                        break;
                    case 7:
                        if (open.Count == 0 || open.Pop() != 'a') { return Refuse("unbalanced"); }
                        names.Pop();
                        break;
                    case 27: case 28: case 33: case 34: Fill(8); break;
                    case 31: case 32: Fill(4); break;
                    case 39: case 40: if (!Text(name, String())) { return false; } break;
                    case 43: case 44: Fill(1); break;
                    case 45: case 46: break;
                    default: return Refuse("unexpected entry " + e);
                }
            }
        }

        private char NodeType(Dictionary<int, char> types)
        {
            int e = _in.ReadByte();
            _read++;
            char k;
            if (e == 46) { return 'v'; }
            if (e == 48) { return types.TryGetValue(Int(), out k) ? k : '\0'; }
            if (e != 47) { return '\0'; }
            int id = Int();
            string n = String();
            k = n.StartsWith("FullSerializer.fsData,", StringComparison.Ordinal) ? 'v'
                : n.StartsWith("System.Collections.Generic.Dictionary`2[[System.String, mscorlib],[FullSerializer.fsData,", StringComparison.Ordinal) ? 'd'
                : n.StartsWith("System.Collections.Generic.List`1[[FullSerializer.fsData,", StringComparison.Ordinal) ? 'l' : '\0';
            if (types.Count < 16) { types[id] = k; }
            return k;
        }

        private void Fill(int n)
        {
            int at = 0;
            while (at < n)
            {
                int got = _in.Read(_b, at, n - at);
                if (got <= 0) { throw new EndOfStreamException(); }
                at += got;
            }
            _read += n;
        }

        private int Int() { Fill(4); return BitConverter.ToInt32(_b, 0); }
        private long Long() { Fill(8); return BitConverter.ToInt64(_b, 0); }

        private string String()
        {
            Fill(1);
            bool wide = _b[0] != 0;
            int n = Int();
            if (n < 0 || n > MaxStringBytes / 2) { throw new InvalidDataException(); }
            int bytes = wide ? n * 2 : n;
            var sb = new StringBuilder(Math.Min(n, 4096));
            var buf = new byte[Math.Min(Math.Max(bytes, 1), 65536)];
            int left = bytes;
            while (left > 0)
            {
                int want = Math.Min(left, buf.Length), at = 0;
                while (at < want)
                {
                    int got = _in.Read(buf, at, want - at);
                    if (got <= 0) { throw new EndOfStreamException(); }
                    at += got;
                }
                if (wide) { for (int i = 0; i < want; i += 2) { sb.Append((char)(buf[i] | (buf[i + 1] << 8))); } }
                else { for (int i = 0; i < want; i++) { sb.Append((char)buf[i]); } }
                left -= want;
            }
            _read += bytes;
            return sb.ToString();
        }
    }
}
