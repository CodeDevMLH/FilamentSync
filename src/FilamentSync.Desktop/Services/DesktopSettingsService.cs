using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace FilamentSync.Desktop.Services;

public class DesktopSettings
{
    [JsonConverter(typeof(StringEnumConverter))]
    public InventoryBackend InventoryBackend { get; set; } = InventoryBackend.Bambuddy;

    public string BambuddyUrl { get; set; } = string.Empty;
    public string BambuddyApiKey { get; set; } = string.Empty;
    public string SpoolmanUrl { get; set; } = string.Empty;

    [JsonConverter(typeof(StringEnumConverter))]
    public BambuddyTagIdMode BambuddyTagIdMode { get; set; } = BambuddyTagIdMode.TrayUuid;

    public bool UseBambuddyColorCatalog { get; set; } = true;

    [JsonConverter(typeof(StringEnumConverter))]
    public FilamentCatalogSource FilamentCatalogSource { get; set; } = FilamentCatalogSource.SpoolmanDb;

    [JsonConverter(typeof(StringEnumConverter))]
    public AppLanguage AppLanguage { get; set; } = AppLanguageExtensions.DetectSystem();

    [JsonConverter(typeof(StringEnumConverter))]
    public AppThemeMode AppThemeMode { get; set; } = AppThemeMode.Auto;

    [JsonConverter(typeof(StringEnumConverter))]
    public AppAccentColor AppAccentColor { get; set; } = AppAccentColor.Green;

    [JsonConverter(typeof(StringEnumConverter))]
    public TextScale TextScale { get; set; } = TextScale.Normal;

    public bool UnknownFilamentEnabled { get; set; } = true;
    public bool StoreSpoolsLocally { get; set; }
    public bool OverrideLocationOnRead { get; set; } = true;
    public bool ShowLogsOnMainPage { get; set; }
    public bool IncludeEmptyWeightInScan { get; set; } = true;
    public int DefaultEmptyWeight { get; set; } = 250;
    public string PreferredNfcReader { get; set; } = string.Empty;

    public decimal? DefaultPrice { get; set; }
    public string DefaultLocation { get; set; } = string.Empty;
    public string DefaultLotNr { get; set; } = string.Empty;
    public DateTime? DefaultBuyDate { get; set; }
}

/// <summary>
/// Persists FilamentSync Desktop settings in ~/.config/FilamentSync/settings.json (Linux)
/// or %APPDATA%\FilamentSync\settings.json (Windows).
/// </summary>
public class DesktopSettingsService
{
    private readonly string configPath;
    private readonly Lock ioLock = new();

    public DesktopSettings Current { get; private set; }

    public string DataDirectory { get; }

    public event Action? SettingsChanged;

    public DesktopSettingsService()
    {
        var configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FilamentSync");
        DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilamentSync");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(DataDirectory);

        configPath = Path.Combine(configDir, "settings.json");
        Current = Load();
        L.Current = Current.AppLanguage;
    }

    public bool IsServerUrlMissing()
    {
        if (Current.InventoryBackend == InventoryBackend.NoBackend) return false;
        var url = Current.InventoryBackend == InventoryBackend.Bambuddy ? Current.BambuddyUrl : Current.SpoolmanUrl;
        return string.IsNullOrWhiteSpace(url);
    }

    public void Save()
    {
        Current.BambuddyUrl = Current.BambuddyUrl?.Trim() ?? string.Empty;
        Current.BambuddyApiKey = Current.BambuddyApiKey?.Trim() ?? string.Empty;
        Current.SpoolmanUrl = Current.SpoolmanUrl?.Trim() ?? string.Empty;
        Current.DefaultLocation = Current.DefaultLocation?.Trim() ?? string.Empty;
        Current.DefaultLotNr = Current.DefaultLotNr?.Trim() ?? string.Empty;
        Current.DefaultEmptyWeight = Math.Max(0, Current.DefaultEmptyWeight);

        lock (ioLock)
        {
            var json = JsonConvert.SerializeObject(Current, Formatting.Indented);
            File.WriteAllText(configPath, json);
        }

        L.Current = Current.AppLanguage;
        SettingsChanged?.Invoke();
    }

    private DesktopSettings Load()
    {
        try
        {
            if (File.Exists(configPath))
            {
                var loaded = JsonConvert.DeserializeObject<DesktopSettings>(File.ReadAllText(configPath));
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // Fall back to defaults on corrupt config.
        }

        return new DesktopSettings();
    }
}
