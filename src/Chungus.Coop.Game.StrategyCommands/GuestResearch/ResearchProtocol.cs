using System;
using System.IO;

namespace Chungus.Coop.Game.StrategyCommands.GuestResearch
{
    public enum ActionKind : byte { Start = 1, Change = 2 }
    public enum Decision : byte
    {
        Applied = 1, WrongPeer = 2, WrongSession = 3, InvalidOrder = 4,
        OutOfOrder = 5, SequenceCollision = 6, NotReady = 7, Forbidden = 8,
        StaleRevision = 9, ActiveChanged = 10, UnknownProject = 11, Unavailable = 12,
        NoChange = 13, NativeWarning = 14, NativeRejected = 15, Indeterminate = 16,
        Busy = 17, WrongThread = 18, NotCancellable = 19
    }

    public struct Request
    {
        public ActionKind Action;
        public Guid Epoch;
        public long Sequence, Revision;
        public int ExpectedActive, Target;

        internal bool Valid()
        {
            return Epoch != Guid.Empty && Sequence > 0 && Revision > 0 && Target > 0 &&
                ((Action == ActionKind.Start && ExpectedActive == 0) ||
                 (Action == ActionKind.Change && ExpectedActive > 0));
        }
    }

    public struct Receipt
    {
        public Guid Epoch;
        public long Sequence, Revision;
        public Decision Code;
    }

    // Distinct message types in the outer transport. Fixed widths, little endian.
    public static class Wire
    {
        public const byte Version = 1;
        public const int RequestBytes = 42, ReceiptBytes = 34;

        public static byte[] Encode(Request r)
        {
            if (!r.Valid()) throw new ArgumentException("Invalid research request");
            using (var stream = new MemoryStream(RequestBytes))
            using (var w = new BinaryWriter(stream))
            {
                w.Write(Version); w.Write((byte)r.Action); w.Write(r.Epoch.ToByteArray());
                w.Write(r.Sequence); w.Write(r.Revision); w.Write(r.ExpectedActive); w.Write(r.Target);
                return stream.ToArray();
            }
        }

        public static bool TryRequest(byte[] bytes, out Request result)
        {
            result = default(Request);
            if (bytes == null || bytes.Length != RequestBytes || bytes[0] != Version) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
            {
                reader.ReadByte();
                var r = new Request { Action = (ActionKind)reader.ReadByte(),
                    Epoch = new Guid(reader.ReadBytes(16)), Sequence = reader.ReadInt64(),
                    Revision = reader.ReadInt64(), ExpectedActive = reader.ReadInt32(), Target = reader.ReadInt32() };
                if (!r.Valid()) return false;
                result = r;
                return true;
            }
        }

        static bool Valid(Receipt r)
        {
            return r.Epoch != Guid.Empty && r.Sequence > 0 && r.Revision >= 0 &&
                Enum.IsDefined(typeof(Decision), r.Code) && (r.Code != Decision.Applied || r.Revision > 0);
        }

        public static byte[] Encode(Receipt r)
        {
            if (!Valid(r)) throw new ArgumentException("Invalid receipt");
            using (var stream = new MemoryStream(ReceiptBytes))
            using (var w = new BinaryWriter(stream))
            {
                w.Write(Version); w.Write((byte)r.Code); w.Write(r.Epoch.ToByteArray());
                w.Write(r.Sequence); w.Write(r.Revision);
                return stream.ToArray();
            }
        }

        public static bool TryReceipt(byte[] bytes, out Receipt result)
        {
            result = default(Receipt);
            if (bytes == null || bytes.Length != ReceiptBytes || bytes[0] != Version) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
            {
                reader.ReadByte();
                var r = new Receipt { Code = (Decision)reader.ReadByte(),
                    Epoch = new Guid(reader.ReadBytes(16)), Sequence = reader.ReadInt64(), Revision = reader.ReadInt64() };
                if (!Valid(r)) return false;
                result = r;
                return true;
            }
        }
    }
}
