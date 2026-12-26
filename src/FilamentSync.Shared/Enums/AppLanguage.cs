using System.Globalization;

namespace BambuMan.Shared.Enums
{
    /// <summary>
    /// Supported UI languages. Declaration order drives the settings picker order.
    /// Persisted by name, so this order is safe to change.
    /// </summary>
    public enum AppLanguage
    {
        English,
        German,
        French,
        Spanish
    }

    public static class AppLanguageExtensions
    {
        public static string NativeName(this AppLanguage language) => language switch
        {
            AppLanguage.German => "Deutsch",
            AppLanguage.French => "Français",
            AppLanguage.Spanish => "Español",
            _ => "English"
        };

        public static string ShortCode(this AppLanguage language) => language switch
        {
            AppLanguage.German => "DE",
            AppLanguage.French => "FR",
            AppLanguage.Spanish => "ES",
            _ => "EN"
        };

        /// <summary>Detect a matching supported language from the current OS UI culture, falling back to English.</summary>
        public static AppLanguage DetectSystem() => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant() switch
        {
            "de" => AppLanguage.German,
            "fr" => AppLanguage.French,
            "es" => AppLanguage.Spanish,
            _ => AppLanguage.English
        };
    }
}
