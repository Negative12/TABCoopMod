namespace TABCoopMod.UI
{
    /// <summary>
    /// Legacy standalone HUD toggle retained as a compatibility facade.
    /// The synchronized 3s resume-from-pause countdown toggle now lives inside
    /// <see cref="CoopQuickMenuPanel"/> to keep the top-left HUD bar compact.
    /// </summary>
    public static class ResumeCountdownToggleButton
    {
        public static void Tick() { }
        public static void Reset() { }
    }
}
