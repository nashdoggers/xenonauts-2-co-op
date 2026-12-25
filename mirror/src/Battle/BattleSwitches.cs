namespace X2Coop.Battle
{
    /// <summary>
    /// The host's two choices for ground battles, both on to begin with: may the guest watch, and may
    /// it command soldiers. The F6 panel sets them for as long as the game runs; the start options
    /// -x2coop.battleWatch=0 and -x2coop.battleOrders=0 set what they begin as. How many soldiers the guest
    /// gets at first is a third choice (-x2coop.battleGuestSoldiers=3; 0 or nothing is half).
    /// </summary>
    internal static class BattleSwitches
    {
        private static readonly HostChoices Choices = new HostChoices(
            () => DebugSettings.GetInt("battleWatch", UI.Permissions.Start) != 0, () => DebugSettings.GetInt("battleOrders", UI.Permissions.Start) != 0,
            DebugSettings.GetInt("battleGuestSoldiers", 0));

        internal static bool Watch { get { return Choices.Watch; } }

        internal static bool Command { get { return Choices.Command; } }

        internal static int Share { get { return Choices.Share; } }

        internal static void StepShare(int by) { Choices.StepShare(by); NoteShare(); }

        internal static void ShareHalf() { Choices.SetShare(0); NoteShare(); }

        private static void NoteShare() { Log.Info("battle: the guest will get " + (Share == 0 ? "half of the soldiers" : Share + " soldier(s)")); }

        internal static void SetWatch(bool on)
        {
            if (on == Watch) { return; }
            if (!on) { BattleWatch.StopSending("the host turned it off"); } // needs the old choice
            Choices.SetWatch(on);
            Note();
        }

        internal static void SetCommand(bool on)
        {
            if (on == Command) { return; }
            Choices.SetCommand(on);
            Note();
        }

        private static void Note() { Log.Info("battle: the host lets the guest watch=" + Watch + " command=" + Command); }
    }
}
