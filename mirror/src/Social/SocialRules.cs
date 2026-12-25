using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace X2Coop.Social
{
    /// <summary>Limits and arithmetic for pings and chat. No game or Unity types, so the unit tests run it.</summary>
    internal static class SocialRules
    {
        public const int MaxChatChars = 120;
        public const int MaxChatBytes = MaxChatChars * 3; // the most UTF-8 needs per UTF-16 unit

        // StrategyConstants.GEOSCAPE_DIMENSIONS. The flat map repeats left and right.
        public const float MapWidth = 1920f;
        public const float MapHeight = 1080f;
        public const int StepsPerUnit = 10; // pings travel in tenths of a map unit
        public const int MaxStepX = (int)MapWidth * StepsPerUnit - 1;
        public const int MaxStepY = (int)MapHeight * StepsPerUnit;

        /// <summary>One plain line: no control, invisible or direction-changing characters, no broken surrogates, at most MaxChatChars.</summary>
        public static string Clean(string raw)
        {
            if (string.IsNullOrEmpty(raw)) { return string.Empty; }
            var sb = new StringBuilder(MaxChatChars);
            for (int i = 0; i < raw.Length && sb.Length < MaxChatChars; i++)
            {
                char c = raw[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= raw.Length || !char.IsLowSurrogate(raw[i + 1])) { continue; }
                    if (sb.Length + 2 > MaxChatChars) { break; }
                    bool hidden = Hidden(CharUnicodeInfo.GetUnicodeCategory(raw, i));
                    i++;
                    if (!hidden) { sb.Append(c).Append(raw[i]); }
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != ' ') { sb.Append(' '); }
                    continue;
                }
                if (!Hidden(CharUnicodeInfo.GetUnicodeCategory(c))) { sb.Append(c); }
            }
            return sb.ToString().TrimEnd();
        }

        private static bool Hidden(UnicodeCategory k)
        {
            return k == UnicodeCategory.Control || k == UnicodeCategory.Format || k == UnicodeCategory.Surrogate
                || k == UnicodeCategory.PrivateUse // unassigned stays: new emoji are unassigned to an old runtime
                || k == UnicodeCategory.LineSeparator || k == UnicodeCategory.ParagraphSeparator;
        }

        /// <summary>Map position to wire steps. False when the point is above or below the map.</summary>
        public static bool ToSteps(float x, float y, out int stepX, out int stepY)
        {
            stepX = stepY = 0;
            if (float.IsNaN(x) || float.IsInfinity(x) || !(y >= 0f && y <= MapHeight)) { return false; }
            double wrapped = x - Math.Floor(x / (double)MapWidth) * MapWidth;
            stepX = (int)Math.Round(wrapped * StepsPerUnit);
            if (stepX > MaxStepX) { stepX = 0; } // rounded up onto the seam
            stepY = (int)Math.Round((double)y * StepsPerUnit);
            return true;
        }

        /// <summary>The copy of map position x that lies closest to cameraX.</summary>
        public static float NearestCopy(float x, float cameraX)
        {
            return x + (float)Math.Round((cameraX - x) / (double)MapWidth) * MapWidth;
        }
    }

    /// <summary>Token bucket: a burst, then a steady rate. Times are seconds from any steady clock.</summary>
    internal sealed class RateGate
    {
        private readonly float _burst, _perSecond;
        private float _tokens, _last;

        public RateGate(int burst, float perSecond) { _burst = burst; _perSecond = perSecond; Reset(); }

        public void Reset() { _tokens = _burst; _last = float.NaN; }

        public bool Take(float now)
        {
            if (now > _last) { _tokens = Math.Min(_burst, _tokens + (now - _last) * _perSecond); }
            _last = now;
            if (_tokens < 1f) { return false; }
            _tokens -= 1f;
            return true;
        }
    }

    internal enum Speaker : byte { Note, Host, Guest }

    internal struct ChatEntry
    {
        public Speaker Who;
        public string Text;
        public float At;
    }

    /// <summary>The last few lines, in memory only.</summary>
    internal sealed class ChatLog
    {
        public const int Keep = 30;
        public readonly List<ChatEntry> Lines = new List<ChatEntry>();

        public void Add(Speaker who, string text, float now)
        {
            if (Lines.Count >= Keep) { Lines.RemoveAt(0); }
            Lines.Add(new ChatEntry { Who = who, Text = text, At = now });
        }
    }

    /// <summary>
    /// Keeps the game's hotkeys quiet while the chat line is open, and until the key that closed it
    /// has been released, so Esc does not also open the pause menu.
    /// </summary>
    internal sealed class TypingGuard
    {
        private int _quiet;

        public bool Open { get; private set; }

        /// <summary>The key that opened the line is up again, so its repeats cannot send or type.</summary>
        public bool Armed { get; private set; }

        public bool Blocking { get { return Open || _quiet > 0; } }

        public void Start() { Open = true; Armed = false; _quiet = 0; }

        public void Stop()
        {
            if (!Open) { return; }
            Open = false;
            _quiet = 2;
        }

        /// <summary>Once per frame. keysHeld: any key that opens, sends or cancels is down.</summary>
        public void Tick(bool keysHeld)
        {
            if (Open) { Armed |= !keysHeld; }
            else if (_quiet > 0) { _quiet = keysHeld ? 2 : _quiet - 1; }
        }
    }
}
