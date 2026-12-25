// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.IO;
using System.IO.Compression;

namespace X2Coop.Net
{
    /// <summary>
    /// Large messages are JSON with long type names and shrink several times over. NetTransport zips
    /// them on the way out and unzips them on arrival, so nobody above it notices. A zipped message
    /// has the top bit of its type byte set, then the unzipped length and the deflated remainder:
    /// [type|0x80:1] [length:4] [deflate of everything after the type byte].
    /// Saves are already compressed and positions must fit one packet; both go out as they are.
    /// </summary>
    internal static class WireZip
    {
        internal const byte Flag = 0x80;
        private const int MinBytes = 600, HeadBytes = 5;

        internal static byte[] Pack(byte[] wire)
        {
            if (wire == null || wire.Length < MinBytes || wire[0] == (byte)MsgType.SaveChunk
                || wire[0] == (byte)MsgType.PosDelta) { return wire; }
            try
            {
                using (var ms = new MemoryStream(wire.Length / 2))
                {
                    ms.WriteByte((byte)(wire[0] | Flag));
                    ms.Write(BitConverter.GetBytes(wire.Length), 0, 4);
                    using (var z = new DeflateStream(ms, CompressionMode.Compress, true)) { z.Write(wire, 1, wire.Length - 1); }
                    return ms.Length < wire.Length ? ms.ToArray() : wire;
                }
            }
            catch (Exception ex)
            {
                Log.Exception("wire zip", ex);
                return wire;
            }
        }

        internal static bool IsPacked(byte[] data)
        {
            return data.Length > HeadBytes && (data[0] & Flag) != 0;
        }

        /// <summary>The original message, or null when the data is damaged or claims too much.</summary>
        internal static byte[] Unpack(byte[] data, int max = Protocol.MaxMessageSize)
        {
            try
            {
                int full = BitConverter.ToInt32(data, 1);
                if (full < 2 || full > max) { return null; }
                var wire = new byte[full];
                wire[0] = (byte)(data[0] & ~Flag);
                using (var ms = new MemoryStream(data, HeadBytes, data.Length - HeadBytes, false))
                using (var z = new DeflateStream(ms, CompressionMode.Decompress))
                {
                    int at = 1, n;
                    while (at < full && (n = z.Read(wire, at, full - at)) > 0) { at += n; }
                    return at == full && z.ReadByte() < 0 ? wire : null;
                }
            }
            catch (Exception) { return null; }
        }
    }
}
