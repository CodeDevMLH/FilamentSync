namespace BambuMan.Shared.Enums
{
    /// <summary>UI colour scheme preference. Persisted by name.</summary>
    public enum AppThemeMode
    {
        Auto,
        Light,
        Dark
    }

    /// <summary>Primary accent colour palette. Persisted by name.</summary>
    public enum AppAccentColor
    {
        Green,
        Cyan,
        Blue,
        Orange,
        Slate
    }

    public static class AppAppearanceExtensions
    {
        public static string SwatchHex(this AppAccentColor accent) => accent switch
        {
            AppAccentColor.Cyan => "#0891B2",
            AppAccentColor.Blue => "#2563EB",
            AppAccentColor.Orange => "#EA580C",
            AppAccentColor.Slate => "#64748B",
            _ => "#00AE42"
        };
    }
}
