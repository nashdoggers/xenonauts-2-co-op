// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System.Collections.Generic;

namespace X2Coop.Replication
{
    /// <summary>
    /// The campaign's timeline holds every alien wave of the campaign with all it brings: half a megabyte as text.
    /// While the clock runs the game changes one thing in it: a step that has happened is no longer Active. To
    /// send it whole for that was a hitch of 40 ms on the host and 90 ms on the guest at each wave, and seconds
    /// of a slow line. So for a long list only the flags travel, all of them, with a print of the list they belong to.
    /// A list with another print takes nothing. A short list, a new one and one that changed in any other way go whole.
    ///
    /// No game types here: the offline tests use this file as it is. InPlaceMark reads the flags and sets them.
    /// Wire: [form:1][print:8][steps:2][one bit a step, lowest first].
    /// </summary>
    internal static class TimelineFlags
    {
        /// <summary>Shorter lists cost next to nothing whole, and the game keeps more in them (a wave's start date).</summary>
        internal const int MinSteps = 50;
        internal const int MaxSteps = ushort.MaxValue;
        private const byte Form = 1;
        private const int Head = 1 + 8 + 2;

        /// <summary>May this change go as flags?</summary>
        /// <param name="known">The guest has this value: it was in the save it loaded, or was sent.</param>
        /// <param name="sent">Print of the list as the guest has it.</param>
        /// <param name="created">The thing it belongs to is new this frame, so the guest does not have it yet.</param>
        internal static bool Enough(bool on, bool known, ulong sent, ulong now, int steps, bool created)
        {
            return on && known && !created && sent == now && steps >= MinSteps && steps <= MaxSteps;
        }

        internal static byte[] Pack(ulong print, IList<bool> active)
        {
            var wire = new byte[Size(active.Count)];
            wire[0] = Form;
            for (int i = 0; i < 8; i++) { wire[1 + i] = (byte)(print >> (8 * i)); }
            wire[9] = (byte)active.Count;
            wire[10] = (byte)(active.Count >> 8);
            for (int i = 0; i < active.Count; i++)
            {
                if (active[i]) { wire[Head + i / 8] |= (byte)(1 << (i % 8)); }
            }
            return wire;
        }

        /// <summary>The flags for a list with this print and this many steps; null when they are for another list.</summary>
        internal static bool[] Read(byte[] wire, ulong print, int steps)
        {
            if (wire == null || steps < 0 || steps > MaxSteps || wire.Length != Size(steps) || wire[0] != Form) { return null; }
            ulong theirs = 0;
            for (int i = 0; i < 8; i++) { theirs |= (ulong)wire[1 + i] << (8 * i); }
            if (theirs != print || (wire[9] | wire[10] << 8) != steps) { return null; }
            var active = new bool[steps];
            for (int i = 0; i < steps; i++) { active[i] = (wire[Head + i / 8] & (1 << (i % 8))) != 0; }
            return active;
        }

        private static int Size(int steps) { return Head + (steps + 7) / 8; }
    }
}
