using System.Collections;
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
