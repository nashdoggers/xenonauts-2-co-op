// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.IO;
using System.Security.Cryptography;

namespace X2Coop.Session
{
    /// <summary>
    /// Puts one offered save together. Memory grows with the bytes that really arrive, never with
    /// the size the offer claims, and chunks must come in order without gaps or repeats (the save
    /// channel is reliable and ordered, so an honest host never does anything else).
    /// </summary>
    internal sealed class SaveAssembly
    {
        /// <summary>Real compressed saves are about 200 KB.</summary>
        internal const long MaxBytes = 64L * 1024 * 1024;

        private readonly long _expect;
        private readonly byte[] _sha;
        private readonly MemoryStream _buf;

        internal SaveAssembly(long expect, byte[] sha)
        {
            if (RefuseOffer(expect, sha) != null) { throw new ArgumentException("offer"); }
            _expect = expect;
            _sha = sha;
            _buf = new MemoryStream((int)Math.Min(expect, 256 * 1024));
        }

        internal static string RefuseOffer(long bytes, byte[] sha)
        {
            if (bytes <= 0 || bytes > MaxBytes) { return "size " + bytes + " is outside 1.." + MaxBytes; }
            return sha == null || sha.Length != 32 ? "no hash" : null;
        }

        internal long Received { get { return _buf.Length; } }
        internal long Expected { get { return _expect; } }
        internal bool Complete { get { return _buf.Length == _expect; } }

        /// <summary>False when the chunk is not the next piece; the stream can not be finished then.</summary>
        internal bool Add(long offset, byte[] data)
        {
            if (data == null || data.Length == 0 || offset != _buf.Length || data.Length > _expect - _buf.Length) { return false; }
            _buf.Write(data, 0, data.Length);
            return true;
        }

        /// <summary>The file, or null when it is unfinished or its hash is not the offered one.</summary>
        internal byte[] Finish(out byte[] hash)
        {
            hash = null;
            if (!Complete) { return null; }
            byte[] file = _buf.ToArray();
            using (SHA256 h = SHA256.Create()) { hash = h.ComputeHash(file); }
            int diff = 0;
            for (int i = 0; i < hash.Length; i++) { diff |= hash[i] ^ _sha[i]; }
            return diff == 0 ? file : null;
        }
    }
}
