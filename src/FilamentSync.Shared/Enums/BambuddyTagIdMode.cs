namespace BambuMan.Shared.Enums
{
    /// <summary>
    /// Which RFID identifier is linked to a newly created Bambuddy spool. Declaration order drives the settings
    /// segmented-button order. Persisted by name, so this order is safe to change.
    /// </summary>
    public enum BambuddyTagIdMode
    {
        /// <summary>Link the 32-character hex tray UUID (AMS-compatible, matches Bambuddy's own AMS auto-import).</summary>
        TrayUuid,

        /// <summary>Legacy: link the 8-character MIFARE hardware tag UID.</summary>
        TagUid
    }

    public static class BambuddyTagIdModeExtensions
    {
        /// <summary>
        /// How the tag ID format is labelled in the ui. Presentation only — the setting is still persisted with
        /// <see cref="Enum.ToString()"/>, so renaming a label here never invalidates a saved choice.
        /// </summary>
        public static string DisplayName(this BambuddyTagIdMode mode) => mode switch
        {
            BambuddyTagIdMode.TrayUuid => "Tray UUID (32-char)",
            BambuddyTagIdMode.TagUid => "Tag UID (8-char legacy)",
            _ => mode.ToString()
        };
    }
}
