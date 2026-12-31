namespace TABCoopMod.UI
{
    /// <summary>
    /// Legacy standalone HUD toggle retained as a compatibility facade.
    /// The Multi-Faction ally-alert mute toggle now lives inside
    /// <see cref="CoopQuickMenuPanel"/> to keep the top-left HUD bar compact.
    /// </summary>
    public static class AllyAlertToggleButton
    {
        public static void Tick() { }
        public static void Reset() { }
    }
}
