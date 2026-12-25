// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using X2Coop.Net;

namespace X2Coop.Orders
{
    /// <summary>What a click on the game's workshop screen asks for.</summary>
    internal enum ProjectClick : byte
    {
        Add = 1,
        AddUnstaffed = 2,   // the guest said yes to the game's "no engineers here" question
        More = 3,
        Up = 4,
        Down = 5,
    }

    /// <summary>
    /// Turns a click on the game's project screens into an order the host already knows. No game types,
    /// so it is tested offline. What was clicked is found by the host's entity number, never by its name.
    /// </summary>
    internal static class ProjectRules
    {
        internal const string Changed = "The queue has just changed. Look again and retry.";

        /// <summary>This project's key on the host's research list, or 0.</summary>
        internal static int ResearchKey(ResearchViewMsg v, int hostId)
        {
            int i = hostId < 0 ? -1 : Array.IndexOf(v.Ids, hostId);
            return i < 0 ? 0 : v.Keys[i];
        }

        internal static EngineeringBase BaseOf(EngineeringViewMsg v, int queueId)
        {
            return queueId < 0 ? null : Array.Find(v.Bases, b => b.QueueId == queueId);
        }

        /// <summary>Null when the order can be made, else why not. Units is only for Add and More.</summary>
        internal static string Resolve(EngineeringViewMsg v, ProjectClick click, int queueId, int id,
            out EngineeringBase at, out EngineeringAction action, out int target)
        {
            action = EngineeringAction.Add;
            target = 0;
            at = BaseOf(v, queueId);
            if (at == null || id < 0) { return Changed; }
            int i;
            if (click == ProjectClick.Add || click == ProjectClick.AddUnstaffed)
            {
                i = Array.FindIndex(v.Items, x => x.Id == id);
                if (i < 0) { return "The host's game does not offer that project now."; }
                action = click == ProjectClick.Add ? EngineeringAction.Add : EngineeringAction.AddUnstaffed;
                target = v.Items[i].Key;
                return null;
            }
            i = Array.FindIndex(at.Queue, x => x.Id == id);
            if (i < 0) { return Changed; }
            action = click == ProjectClick.More ? EngineeringAction.More : EngineeringAction.MoveUp;
            if (click == ProjectClick.Up && i == 0) { return "That is already first."; }
            // The game swaps two neighbours, so one down is the next one up.
            if (click == ProjectClick.Down && ++i == at.Queue.Length) { return "That is already last."; }
            target = at.Queue[i].Key;
            return null;
        }
    }

    /// <summary>
    /// The one click that waits while the last order is under way. Clicking the same button again adds to it,
    /// so that five quick clicks on plus are five units.
    /// </summary>
    internal sealed class ProjectWish
    {
        internal bool Any { get; private set; }
        internal ProjectClick Click { get; private set; }
        internal int Queue { get; private set; }
        internal int Id { get; private set; }
        internal int Units { get; private set; }

        /// <summary>False when there is no room: the player has to be told.</summary>
        internal bool Keep(ProjectClick click, int queue, int id, int units)
        {
            if (Any)
            {
                int most = click == ProjectClick.More ? EngineeringLimits.More
                    : click == ProjectClick.Up || click == ProjectClick.Down ? 0 : EngineeringLimits.Units;
                if (click != Click || queue != Queue || id != Id || units > most - Units) { return false; }
                Units += units;
                return true;
            }
            Any = true;
            Click = click;
            Queue = queue;
            Id = id;
            Units = units;
            return true;
        }

        internal void Clear() { Any = false; }
    }
}
