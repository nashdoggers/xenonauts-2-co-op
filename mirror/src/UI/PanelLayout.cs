// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;

namespace X2Coop.UI
{
    /// <summary>
    /// Where the messages under the banner go and how tall the lists in the windows may be, in 1080p units.
    /// A 1280x720 screen is 1280x720 of them, the smallest one all of this has to fit. No Unity types, so the
    /// offline tests run it.
    /// </summary>
    internal static class PanelLayout
    {
        /// <summary>The banner ends here. Pause line, hint and notice follow below each other.</summary>
        internal const float Top = 126f;
        private const float Gap = 2f, Side = 8f;

        /// <summary>The pause line, the answer to a click on the clock, or both.</summary>
        internal static float TimeHeight(bool pause, bool answer) { return pause && answer ? 50f : pause || answer ? 28f : 0f; }

        /// <summary>How far a message this tall moves the ones below it.</summary>
        internal static float Room(float height) { return height > 0f ? height + Gap : 0f; }

        /// <summary>
        /// A message wants this width. It gets the middle of the screen, or the wider space beside the open
        /// F6 window when that would hide a part of it. No window in the way: winLeft = winRight.
        /// </summary>
        internal static void Across(float want, float screen, float winLeft, float winRight, out float x, out float width)
        {
            width = Math.Min(want, screen - 2f * Side);
            x = (screen - width) * 0.5f;
            if (winRight <= winLeft || x >= winRight || x + width <= winLeft) { return; }
            float left = winLeft - 2f * Side, right = screen - winRight - 2f * Side;
            if (Math.Max(left, right) < 300f) { return; } // no better place
            width = Math.Min(width, Math.Max(left, right));
            x = right >= left ? winRight + Side : winLeft - Side - width;
        }

        /// <summary>
        /// The list in the pack window, which opens a fifth down the screen. The ground is the last group, so an
        /// end below the edge of the screen would hide what lies there.
        /// </summary>
        internal static float PackList(int lines, float screen)
        {
            return Math.Min(lines * 27f + 12f, Math.Max(160f, Math.Min(620f, screen * 0.8f - 130f)));
        }

        /// <summary>
        /// The sections of the F6 window: as tall as they are, but no taller than what the rest of the window
        /// leaves of the screen below its top edge.
        /// </summary>
        internal static float Sections(float content, float screen, float windowTop, float rest)
        {
            float most = Math.Max(160f, Math.Min(560f, screen - windowTop - rest - Side));
            return Math.Max(30f, Math.Min(most, content + Side));
        }
    }
}
