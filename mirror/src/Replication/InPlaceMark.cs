using System;
using System.Collections;
using System.Collections.Generic;
using Artitas;
using Strategy.Data.EntityEffects;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;

namespace X2Coop.Replication
{
    /// <summary>Cheap change marks for the components ReplicationSource.PollInPlace watches.</summary>
    internal static class InPlaceMark
    {
        /// <summary>
        /// A number that changes when the game edits a watched component in place; false for any
        /// other component. The campaign timeline is half a megabyte as text and took 45 ms to
        /// serialise, only to learn that nothing had changed. Its one self-editing part is
        /// PrerequisiteClockStepEffect.Active, so the flags and the shape of the list are enough.
        /// </summary>
        internal static bool TryGet(IComponent c, out int mark)
        {
            mark = 17;
            if (c is ProjectFinishedDateTimeComponent dates)
            {
                for (int i = 0; dates.value != null && i < dates.value.Count; i++)
                {
                    mark = unchecked(mark * 31 + dates.value[i].GetHashCode());
                }
                return true;
            }
            if (c is TimelineComponent line)
            {
                MarkEffects(line.value, ref mark);
                return true;
            }
            return false;
        }

        /// <summary>
        /// The timeline's steps in the order of its list, for TimelineFlags. Returns a print of everything about that
        /// list but the flags: two PCs with the same list get the same print, so type names count, not their numbers.
        /// </summary>
        internal static ulong Steps(TimelineComponent line, List<PrerequisiteClockStepEffect> steps)
        {
            ulong print = 14695981039346656037UL;
            ListSteps(line.value, steps, ref print);
            return print;
        }

        private static void ListSteps(IEnumerable effects, List<PrerequisiteClockStepEffect> steps, ref ulong print)
        {
            Mix(ref print, 1UL);
            if (effects == null) { Mix(ref print, 2UL); return; } // a save may turn no list into an empty one
            foreach (object e in effects)
            {
                Mix(ref print, e == null ? 3UL : PrintOf(e.GetType()));
                if (e is PrerequisiteClockStepEffect step)
                {
                    steps.Add(step);
                    Mix(ref print, step.Repeatable ? 4UL : 5UL);
                }
                if (e is IConditionalEntityEffect both)
                {
                    ListSteps(both.SuccessEffects, steps, ref print);
                    ListSteps(both.FailureEffects, steps, ref print);
                }
            }
            Mix(ref print, 2UL);
        }

        private static readonly Dictionary<Type, ulong> TypePrints = new Dictionary<Type, ulong>();

        private static ulong PrintOf(Type t)
        {
            ulong p;
            if (!TypePrints.TryGetValue(t, out p)) { TypePrints[t] = p = CanonicalJson.Fnv1a64(t.FullName); }
            return p;
        }

        private static void Mix(ref ulong print, ulong with) { print = unchecked((print ^ with) * 1099511628211UL); }

        /// <summary>Host: the flags as they are now, ready to be sent.</summary>
        internal static byte[] PackFlags(TimelineComponent line)
        {
            var steps = new List<PrerequisiteClockStepEffect>();
            ulong print = Steps(line, steps);
            var active = new bool[steps.Count];
            for (int i = 0; i < active.Length; i++) { active[i] = steps[i].Active; }
            return TimelineFlags.Pack(print, active);
        }

        /// <summary>
        /// Guest: set the flags on the list it has, in place, as the host's game did. The game's own table of the steps
        /// holds the same objects, so nothing has to be built again. False when they belong to another list.
        /// </summary>
        internal static bool TakeFlags(TimelineComponent line, byte[] wire)
        {
            var steps = new List<PrerequisiteClockStepEffect>();
            bool[] active = TimelineFlags.Read(wire, Steps(line, steps), steps.Count);
            for (int i = 0; active != null && i < active.Length; i++) { steps[i].Active = active[i]; }
            return active != null;
        }

        private static void MarkEffects(IEnumerable effects, ref int mark)
        {
            if (effects == null) { return; }
            foreach (object e in effects)
            {
                mark = unchecked(mark * 31 + (e == null ? 0 : e.GetType().GetHashCode()));
                if (e is PrerequisiteClockStepEffect step)
                {
                    mark = unchecked(mark * 31 + (step.Active ? 1 : 2));
                }
                if (e is IConditionalEntityEffect both)
                {
                    MarkEffects(both.SuccessEffects, ref mark);
                    MarkEffects(both.FailureEffects, ref mark);
                }
            }
        }
    }
}
