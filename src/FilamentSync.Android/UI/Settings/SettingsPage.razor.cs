using BambuMan.Components.Common;
using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Resolvers;
using BambuMan.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using SpoolMan.Api.Api;
using SpoolMan.Api.Extensions;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

namespace BambuMan.UI.Settings;

public partial class SettingsPage
{
    public const string KeySpoolmanUrl = "spoolman_url";
    public const string KeyDefaultBuyDate = "default_buy_date";
    public const string KeyDefaultPrice = "default_price";
    public const string KeyDefaultLotNr = "default_lot_nr";
    public const string KeyDefaultLocation = "default_location";
    public const string UnknownFilamentEnabled = "unknown_filament_enabled";
    public const string ShowLogsOnMainPage = "show_logs_on_main_page";
    public const string ShowKeyboardOnSpoolRead = "show_keyboard_on_spool_read";
    public const string FullTagScanAndUpload = "full_tag_scan_and_upload";
    public const string TagUploadConsentShown = "tag_upload_consent_shown";
    public const string KeyInventoryBackend = "inventory_backend";
    public const string KeyBambuddyUrl = "bambuddy_url";
    public const string KeyBambuddyApiKey = "bambuddy_api_key";
    public const string KeyBambuddyTagIdMode = "bambuddy_tag_id_mode";
    public const string KeyUseBambuddyColorCatalog = "use_bambuddy_color_catalog";
    public const string KeyFilamentCatalogSource = "filament_catalog_source";
    public const string KeyAppLanguage = "app_language";
    public const string KeyAppThemeMode = "app_theme_mode";
    public const string KeyAppAccentColor = "app_accent_color";
    public const string KeyVibrateOnScan = "vibrate_on_scan";
    public const string KeySoundOnScan = "sound_on_scan";
    public const string KeyIncludeEmptyWeightInScan = "include_empty_weight_in_scan";
    public const string KeyDefaultEmptyWeight = "default_empty_weight";
    public const string KeyStoreSpoolsLocally = "store_spools_locally";
    public const string KeyOverrideLocationOnRead = "override_location_on_read_v2";
    public const string KeyTextScale = "text_scale";

    /// <summary>Raised after a setting is stored, for parts of the ui outside this page that depend on it (the menu).</summary>
    public static event Action? SettingsChanged;

    private IHost? apiHost;
    private string? apiHostUrl;

    private bool consentVisible;
    private bool consentDismissible;
    private bool testingConnection;
    private bool refreshingDatabases;
    private FilamentCatalogService.CatalogCacheStatus? cacheStatus;

    [Inject] private SettingsPageViewModel Vm { get; set; } = null!;
    [Inject] private ILogger<SettingsPage> Logger { get; set; } = null!;
    [Inject] private IInventoryBackendResolver Backends { get; set; } = null!;
    [Inject] private FilamentCatalogService CatalogService { get; set; } = null!;
    [Inject] private QrScanService QrScan { get; set; } = null!;
    [Inject] private ToastService Toasts { get; set; } = null!;

    /// <summary>
    /// The active inventory backend. An explicit saved choice always wins; with no saved choice, an upgrade from a
    /// Spoolman-only build (a Spoolman URL is already stored) keeps Spoolman, while a fresh install defaults to Bambuddy.
    /// </summary>
    public static InventoryBackend GetInventoryBackend()
    {
        if (Enum.TryParse<InventoryBackend>(Preferences.Default.Get(KeyInventoryBackend, string.Empty), out var backend))
            return backend;

        // No saved choice yet: keep existing Spoolman users (they already have a Spoolman URL) on Spoolman;
        // brand-new installs start on Bambuddy.
        return string.IsNullOrEmpty(Preferences.Default.Get(KeySpoolmanUrl, string.Empty)) ? InventoryBackend.Bambuddy : InventoryBackend.Spoolman;
    }

    /// <summary>
    /// True when the selected backend needs a server url and none is stored. "No backend" is a valid configured state
    /// without one.
    /// </summary>
    public static bool IsServerUrlMissing()
    {
        var backend = GetInventoryBackend();

        if (backend == InventoryBackend.NoBackend) return false;

        var activeUrl = backend == InventoryBackend.Bambuddy
            ? Preferences.Default.Get(KeyBambuddyUrl, string.Empty)
            : Preferences.Default.Get(KeySpoolmanUrl, string.Empty);

        return string.IsNullOrWhiteSpace(activeUrl);
    }

    /// <summary>The saved text size; normal size until one is chosen.</summary>
    public static TextScale GetTextScale() =>
        Enum.TryParse<TextScale>(Preferences.Default.Get(KeyTextScale, string.Empty), out var scale) ? scale : TextScale.Normal;

    /// <summary>The saved Bambuddy RFID tag ID format; defaults to the 32-char AMS-compatible tray UUID.</summary>
    public static BambuddyTagIdMode GetBambuddyTagIdMode() =>
        Enum.TryParse<BambuddyTagIdMode>(Preferences.Default.Get(KeyBambuddyTagIdMode, string.Empty), out var mode) ? mode : BambuddyTagIdMode.TrayUuid;

    /// <summary>Whether to resolve Bambu Lab color names and effects from Bambuddy's own color catalog (default true).</summary>
    public static bool GetUseBambuddyColorCatalog() =>
        Preferences.Default.Get(KeyUseBambuddyColorCatalog, true);

    /// <summary>The saved filament database source; defaults to BambuMan's embedded SpoolmanDB.</summary>
    public static FilamentCatalogSource GetFilamentCatalogSource() =>
        Enum.TryParse<FilamentCatalogSource>(Preferences.Default.Get(KeyFilamentCatalogSource, string.Empty), out var source) ? source : FilamentCatalogSource.SpoolmanDb;

    /// <summary>The saved UI language; auto-detects system language (DE/FR/ES/EN) until one is explicitly chosen.</summary>
    public static AppLanguage GetAppLanguage() =>
        Enum.TryParse<AppLanguage>(Preferences.Default.Get(KeyAppLanguage, string.Empty), out var language) ? language : AppLanguageExtensions.DetectSystem();

    /// <summary>The saved UI theme mode (Auto / Light / Dark).</summary>
    public static AppThemeMode GetAppThemeMode() =>
        Enum.TryParse<AppThemeMode>(Preferences.Default.Get(KeyAppThemeMode, string.Empty), out var mode) ? mode : AppThemeMode.Auto;

    /// <summary>The saved accent colour palette (defaults to Bambu green).</summary>
    public static AppAccentColor GetAppAccentColor() =>
        Enum.TryParse<AppAccentColor>(Preferences.Default.Get(KeyAppAccentColor, string.Empty), out var accent) ? accent : AppAccentColor.Green;

    /// <summary>Whether to vibrate briefly when an NFC tag or barcode is scanned (default true).</summary>
    public static bool GetVibrateOnScan() =>
        Preferences.Default.Get(KeyVibrateOnScan, true);

    /// <summary>Whether NFC scan / error tones are enabled (default true; false silences both Android NFC chime and error tone).</summary>
    public static bool GetSoundOnScan() =>
        Preferences.Default.Get(KeySoundOnScan, true);

    /// <summary>Whether scanned spool weight includes empty spool weight (default true -> 1250 g for 1 kg + 250 g core).</summary>
    public static bool GetIncludeEmptyWeightInScan() =>
        Preferences.Default.Get(KeyIncludeEmptyWeightInScan, true);

    /// <summary>Default empty spool core weight in grams (default 250 g).</summary>
    public static int GetDefaultEmptyWeight() =>
        Math.Max(0, Preferences.Default.Get(KeyDefaultEmptyWeight, BambuddyManager.CoreWeight));

    private static string AppVersionString
    {
        get
        {
            var v = AppInfo.Current.VersionString;
            return string.IsNullOrWhiteSpace(v) ? "1.2.0" : v;
        }
    }

    private IReadOnlyList<CustomSelect.SelectOption> CatalogSourceOptions =>
        Enum.GetValues<FilamentCatalogSource>()
            .Select(s => new CustomSelect.SelectOption(s.ToString(), s.DisplayName()))
            .ToList();

    private static string ThemeLabel(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => L.T("settings.theme_light"),
        AppThemeMode.Dark => L.T("settings.theme_dark"),
        _ => L.T("settings.theme_auto")
    };

    private static string AccentLabel(AppAccentColor accent) => accent switch
    {
        AppAccentColor.Cyan => L.T("settings.accent_cyan"),
        AppAccentColor.Blue => L.T("settings.accent_blue"),
        AppAccentColor.Orange => L.T("settings.accent_orange"),
        AppAccentColor.Slate => L.T("settings.accent_slate"),
        _ => L.T("settings.accent_green")
    };

    protected override void OnInitialized()
    {
        try
        {
            Observe(Vm);

            Vm.InventoryBackend = GetInventoryBackend();
            Vm.TextScale = GetTextScale();
            Vm.SpoolmanUrl = Preferences.Default.Get(KeySpoolmanUrl, string.Empty);
            Vm.BambuddyUrl = Preferences.Default.Get(KeyBambuddyUrl, string.Empty);
            Vm.BambuddyApiKey = Preferences.Default.Get(KeyBambuddyApiKey, string.Empty);
            Vm.BambuddyTagIdMode = GetBambuddyTagIdMode();
            Vm.UseBambuddyColorCatalog = GetUseBambuddyColorCatalog();
            Vm.FilamentCatalogSource = GetFilamentCatalogSource();
            Vm.AppLanguage = GetAppLanguage();
            Vm.AppThemeMode = GetAppThemeMode();
            Vm.AppAccentColor = GetAppAccentColor();
            Vm.VibrateOnScan = GetVibrateOnScan();
            Vm.SoundOnScan = GetSoundOnScan();
            Vm.IncludeEmptyWeightInScan = GetIncludeEmptyWeightInScan();
            Vm.DefaultEmptyWeight = GetDefaultEmptyWeight();
            var rawBuyDate = Preferences.Default.Get(KeyDefaultBuyDate, string.Empty);
            Vm.BuyDate = DateTime.TryParseExact(rawBuyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exactDate)
                ? exactDate
                : DateTime.TryParse(rawBuyDate, CultureInfo.CurrentCulture, out var fallbackDate) ? fallbackDate : null;
            var rawPrice = Preferences.Default.Get(KeyDefaultPrice, string.Empty);
            Vm.DefaultPrice = decimal.TryParse(rawPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var invPrice)
                ? invPrice
                : decimal.TryParse(rawPrice, NumberStyles.Any, NumberFormatInfo.CurrentInfo, out var curPrice) ? curPrice : null;
            Vm.DefaultLotNr = Preferences.Default.Get(KeyDefaultLotNr, string.Empty);
            Vm.DefaultLocation = Preferences.Default.Get(KeyDefaultLocation, string.Empty);
            Vm.UnknownFilamentEnabled = Preferences.Default.Get(UnknownFilamentEnabled, true);
            Vm.ShowLogsOnMainPage = Preferences.Default.Get(ShowLogsOnMainPage, false);
            Vm.ShowKeyboardOnSpoolRead = Preferences.Default.Get(ShowKeyboardOnSpoolRead, true);
            Vm.FullTagScanAndUpload = Preferences.Default.Get(FullTagScanAndUpload, false);
            Vm.StoreSpoolsLocally = Preferences.Default.Get(KeyStoreSpoolsLocally, false);
            Vm.OverrideLocationOnRead = Preferences.Default.Get(KeyOverrideLocationOnRead, true);

            cacheStatus = CatalogService.GetCacheStatus();

            // First visit: ask about the research upload before anything else.
            if (!Preferences.Default.Get(TagUploadConsentShown, false))
            {
                consentDismissible = false;
                consentVisible = true;
            }

            _ = LoadLocationsAsync();
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Error in OnInitialized");
        }
    }

    #region Persistence

    /// <summary>
    /// Stores every field that passes its validation. Called after each change, so leaving the page — by the menu, the
    /// back button or closing the app — never loses an edit.
    /// </summary>
    private void Persist()
    {
        Preferences.Default.Set(KeyInventoryBackend, Vm.InventoryBackend.ToString());

        // One visible URL field proxies to the active backend; persist both so the inactive one isn't lost.
        // With no backend selected the field is hidden, so persist the stored urls anyway — switching to that mode
        // must not discard them.
        var spoolmanUrl = Vm.SpoolmanUrl?.Trim() ?? string.Empty;
        var bambuddyUrl = Vm.BambuddyUrl?.Trim() ?? string.Empty;
        var bambuddyApiKey = Vm.BambuddyApiKey?.Trim() ?? string.Empty;

        if (Vm.IsNoBackend || Vm.ValidateServerUrl())
        {
            Preferences.Default.Set(KeySpoolmanUrl, spoolmanUrl);
            Preferences.Default.Set(KeyBambuddyUrl, bambuddyUrl);
        }

        if (!Vm.IsBambuddy || Vm.ValidateBambuddyApiKey() || string.IsNullOrEmpty(bambuddyApiKey))
            Preferences.Default.Set(KeyBambuddyApiKey, bambuddyApiKey);

        Preferences.Default.Set(KeyBambuddyTagIdMode, Vm.BambuddyTagIdMode.ToString());
        Preferences.Default.Set(KeyUseBambuddyColorCatalog, Vm.UseBambuddyColorCatalog);
        Preferences.Default.Set(KeyFilamentCatalogSource, Vm.FilamentCatalogSource.ToString());
        Preferences.Default.Set(KeyAppLanguage, Vm.AppLanguage.ToString());
        Preferences.Default.Set(KeyAppThemeMode, Vm.AppThemeMode.ToString());
        Preferences.Default.Set(KeyAppAccentColor, Vm.AppAccentColor.ToString());
        Preferences.Default.Set(KeyVibrateOnScan, Vm.VibrateOnScan);
        Preferences.Default.Set(KeySoundOnScan, Vm.SoundOnScan);
        if (CrossNfc.IsSupported) CrossNfc.Current.SilencePlatformSound = !Vm.SoundOnScan;
        Preferences.Default.Set(KeyIncludeEmptyWeightInScan, Vm.IncludeEmptyWeightInScan);
        Preferences.Default.Set(KeyDefaultEmptyWeight, Math.Max(0, Vm.DefaultEmptyWeight));

        if (Backends.Resolve(InventoryBackend.Bambuddy) is BambuddyManager bambuddy)
        {
            var connChanged = bambuddy.ApiUrl != bambuddyUrl || bambuddy.ApiKey != bambuddyApiKey;
            var colorCatalogTurnedOn = !bambuddy.UseBambuddyColorCatalog && Vm.UseBambuddyColorCatalog;

            bambuddy.ApiUrl = bambuddyUrl;
            bambuddy.ApiKey = bambuddyApiKey;
            bambuddy.TagIdMode = Vm.BambuddyTagIdMode;
            bambuddy.UseBambuddyColorCatalog = Vm.UseBambuddyColorCatalog;
            bambuddy.IncludeEmptyWeightInScan = Vm.IncludeEmptyWeightInScan;
            bambuddy.DefaultEmptyWeight = Math.Max(0, Vm.DefaultEmptyWeight);
            if (bambuddy.CatalogSource != Vm.FilamentCatalogSource)
            {
                bambuddy.CatalogSource = Vm.FilamentCatalogSource;
                bambuddy.InvalidateCatalog();
            }
            if (colorCatalogTurnedOn) bambuddy.InvalidateColorCatalog();
            if (connChanged) bambuddy.ResetInitialization();
        }

        if (Backends.Resolve(InventoryBackend.Spoolman) is SpoolmanManager spoolman)
            spoolman.ApiUrl = spoolmanUrl;

        if (Backends.Resolve(InventoryBackend.NoBackend) is NoBackendManager noBackend)
            noBackend.StoreSpoolsLocally = Vm.StoreSpoolsLocally;

        if (Vm.BuyDate == null) Preferences.Default.Remove(KeyDefaultBuyDate);
        else Preferences.Default.Set(KeyDefaultBuyDate, Vm.BuyDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        if (Vm.ValidateDefaultPrice())
        {
            if (Vm.DefaultPrice == null) Preferences.Default.Remove(KeyDefaultPrice);
            else Preferences.Default.Set(KeyDefaultPrice, Vm.DefaultPrice.Value.ToString("0.00", CultureInfo.InvariantCulture));
        }

        Preferences.Default.Set(KeyDefaultLotNr, Vm.DefaultLotNr?.Trim() ?? string.Empty);
        Preferences.Default.Set(KeyDefaultLocation, Vm.DefaultLocation?.Trim() ?? string.Empty);
        Preferences.Default.Set(UnknownFilamentEnabled, Vm.UnknownFilamentEnabled);
        Preferences.Default.Set(ShowLogsOnMainPage, Vm.ShowLogsOnMainPage);
        Preferences.Default.Set(ShowKeyboardOnSpoolRead, Vm.ShowKeyboardOnSpoolRead);
        Preferences.Default.Set(FullTagScanAndUpload, Vm.FullTagScanAndUpload);
        Preferences.Default.Set(KeyStoreSpoolsLocally, Vm.StoreSpoolsLocally);
        Preferences.Default.Set(KeyOverrideLocationOnRead, Vm.OverrideLocationOnRead);

        foreach (var manager in Backends.All) manager.OverrideLocationOnRead = Vm.OverrideLocationOnRead;

        SettingsChanged?.Invoke();
    }

    /// <summary>Applies a change made outside a bound input (switch, clear button) and stores it.</summary>
    private void Set(Action change)
    {
        change();
        Persist();
    }

    private void SelectBackend(InventoryBackend backend)
    {
        if (Vm.InventoryBackend == backend) return;

        // The url field now shows another backend's url; its old message doesn't apply to it.
        Vm.ServerUrlError = null;
        Vm.BambuddyApiKeyError = null;

        Vm.InventoryBackend = backend;
        Preferences.Default.Set(KeyInventoryBackend, backend.ToString());
        SettingsChanged?.Invoke();

        _ = LoadLocationsAsync();
    }

    private void SelectTextScale(TextScale scale)
    {
        if (Vm.TextScale == scale) return;

        Vm.TextScale = scale;
        Preferences.Default.Set(KeyTextScale, scale.ToString());

        // The layout applies the new size to every page, this one included.
        SettingsChanged?.Invoke();
    }

    private void SelectBambuddyTagIdMode(BambuddyTagIdMode mode)
    {
        if (Vm.BambuddyTagIdMode == mode) return;

        Vm.BambuddyTagIdMode = mode;
        Preferences.Default.Set(KeyBambuddyTagIdMode, mode.ToString());

        if (Backends.Resolve(InventoryBackend.Bambuddy) is BambuddyManager bambuddy) bambuddy.TagIdMode = mode;

        SettingsChanged?.Invoke();
    }

    private void SelectAppLanguage(AppLanguage language)
    {
        if (Vm.AppLanguage == language) return;

        Vm.AppLanguage = language;
        Preferences.Default.Set(KeyAppLanguage, language.ToString());
        L.Current = language;
        SettingsChanged?.Invoke();
    }

    private void SelectAppThemeMode(AppThemeMode mode)
    {
        if (Vm.AppThemeMode == mode) return;

        Vm.AppThemeMode = mode;
        Preferences.Default.Set(KeyAppThemeMode, mode.ToString());
        SettingsChanged?.Invoke();
    }

    private void SelectAppAccentColor(AppAccentColor accent)
    {
        if (Vm.AppAccentColor == accent) return;

        Vm.AppAccentColor = accent;
        Preferences.Default.Set(KeyAppAccentColor, accent.ToString());
        SettingsChanged?.Invoke();
    }

    private void SelectFilamentCatalogSource(string value)
    {
        if (!Enum.TryParse<FilamentCatalogSource>(value, out var source)) return;
        if (Vm.FilamentCatalogSource == source) return;

        Vm.FilamentCatalogSource = source;
        Persist();
    }

    private async Task RefreshDatabasesAsync()
    {
        refreshingDatabases = true;
        try
        {
            var (ok, status, error) = await CatalogService.RefreshOnlineDatabasesAsync();
            cacheStatus = status;

            if (Backends.Resolve(InventoryBackend.Bambuddy) is BambuddyManager bambuddy)
                bambuddy.InvalidateCatalog();

            if (ok) Toasts.Show(L.T("settings.db_refreshed"), ToastKind.Success);
            else Toasts.Show(L.T("msg.conn_failed", error), ToastKind.Error, true);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error refreshing filament databases");
            Toasts.Show(L.T("msg.conn_failed", ex.Message), ToastKind.Error, true);
        }
        finally
        {
            refreshingDatabases = false;
        }
    }

    private void ClearDatabaseCache()
    {
        CatalogService.ClearCaches(includeLearnedBarcodes: false);
        cacheStatus = CatalogService.GetCacheStatus();

        if (Backends.Resolve(InventoryBackend.Bambuddy) is BambuddyManager bambuddy)
            bambuddy.InvalidateCatalog();

        Toasts.Show(L.T("settings.db_cache_cleared"), ToastKind.Success);
    }

    private void ClearApiKey() => Set(() => Vm.BambuddyApiKey = null);

    #endregion

    #region QR scan

    private async Task ScanQrAsync(string target)
    {
        try
        {
            // URLs are validated against the URL regex; API keys (and other free text) are not.
            var value = await QrScan.ScanAsync(requireUrl: target.EndsWith("url", StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(value)) return;

            Vm.ApplyScanResult(target, value);
            Persist();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error scanning qrcode");
        }
    }

    #endregion

    #region Consent

    private void ShowConsentInfo()
    {
        consentDismissible = true;
        consentVisible = true;
    }

    private void SetFullTagScanAndUpload(bool value) => Set(() => Vm.FullTagScanAndUpload = value);

    private Task OnConsentResultAsync(bool accepted)
    {
        consentVisible = false;

        Preferences.Default.Set(TagUploadConsentShown, true);
        SetFullTagScanAndUpload(accepted);

        return Task.CompletedTask;
    }

    #endregion

    #region Locations

    private async Task LoadLocationsAsync()
    {
        try
        {
            // "No backend" promises nothing is sent to an inventory server, so its suggestions are the stored spools' locations.
            if (Vm.IsNoBackend)
            {
                Vm.ExistingLocations = Backends.Resolve(InventoryBackend.NoBackend).ExistingLocations;
                return;
            }

            if (Vm.IsBambuddy)
            {
                await FetchBambuddyLocationsAsync();
                return;
            }

            if (!EnsureApiHost()) return;

            await FetchLocationsAsync();
        }
        catch (Exception)
        {
            //ignore
        }
    }

    private async Task<bool> FetchBambuddyLocationsAsync()
    {
        if (string.IsNullOrWhiteSpace(Vm.BambuddyUrl)) return false;
        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return false;

        var changed = bambuddy.ApiUrl != Vm.BambuddyUrl || bambuddy.ApiKey != Vm.BambuddyApiKey;
        bambuddy.ApiUrl = Vm.BambuddyUrl;
        bambuddy.ApiKey = Vm.BambuddyApiKey;
        if (changed) bambuddy.ResetInitialization();
        if (!bambuddy.IsInitialized) await bambuddy.Init();

        await bambuddy.RefreshLocationsAsync();
        Vm.ExistingLocations = bambuddy.ExistingLocations;
        Vm.LocationsFetched = true;
        return true;
    }

    private async Task FetchLocationsAsync()
    {
        var settingApi = apiHost!.Services.GetRequiredService<ISettingApi>();
        var locationsRequest = await settingApi.GetSettingSettingKeyGetOrDefaultAsync("locations");

        if (locationsRequest != null && locationsRequest.TryOk(out var locations))
        {
            Vm.ExistingLocations = JsonConvert.DeserializeObject<string[]>(locations.Value) ?? [];
            Vm.LocationsFetched = true;
        }
    }

    private bool EnsureApiHost()
    {
        if (string.IsNullOrEmpty(Vm.SpoolmanUrl)) return false;

        if (apiHost != null && apiHostUrl == Vm.SpoolmanUrl) return true;

        apiHost = CreateSpoolmanHost(Vm.SpoolmanUrl, withRetry: true);
        apiHostUrl = Vm.SpoolmanUrl;
        return true;
    }

    private static IHost CreateSpoolmanHost(string url, bool withRetry)
    {
        var apiUrl = url.EndsWith('/') ? url[..^1] : url;
        apiUrl = apiUrl.Contains("api/v1") ? apiUrl : $"{apiUrl}/api/v1";

        return Host.CreateDefaultBuilder([]).ConfigureServices((_, services) =>
            {
                services.AddApi(options =>
                {
                    options.AddApiHttpClients(client =>
                    {
                        client.BaseAddress = new Uri(apiUrl);
                        client.Timeout = TimeSpan.FromSeconds(2);

                        if (!string.IsNullOrEmpty(client.BaseAddress.UserInfo))
                            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(client.BaseAddress.UserInfo)));
                    }, builder =>
                    {
                        if (withRetry) builder.AddRetryPolicy(3);
                    });
                });
            })
            .Build();
    }

    private async Task RefreshLocationsAsync()
    {
        try
        {
            if (Vm.IsBambuddy)
            {
                if (!await FetchBambuddyLocationsAsync())
                {
                    Toasts.Show(L.T("msg.set_url_first"));
                    return;
                }

                Toasts.Show(L.T("msg.locations_refreshed"), ToastKind.Success);
                return;
            }

            if (!EnsureApiHost())
            {
                Toasts.Show(L.T("msg.set_url_first"));
                return;
            }

            await FetchLocationsAsync();

            Toasts.Show(L.T("msg.locations_refreshed"), ToastKind.Success);
        }
        catch (Exception)
        {
            Toasts.Show(L.T("msg.locations_failed"), ToastKind.Error);
        }
    }

    #endregion

    #region Test connection

    private async Task TestConnectionAsync()
    {
        testingConnection = true;

        try
        {
            if (!Vm.ValidateServerUrl())
            {
                Toasts.Show(Vm.ServerUrlError ?? L.T("msg.invalid_url"), ToastKind.Error, true);
                return;
            }

            // A server on the LAN needs local network access (Android 17+); a public one still works without it
            if (!await LocalNetworkPermission.EnsureAsync()) Toasts.Show(LocalNetworkPermission.DeniedMessage, ToastKind.Error, true);

            if (Vm.IsBambuddy) await TestBambuddyUrlAsync();
            else await TestSpoolmanUrlAsync();
        }
        finally
        {
            testingConnection = false;
        }
    }

    private async Task TestSpoolmanUrlAsync()
    {
        try
        {
            var url = Vm.SpoolmanUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                Toasts.Show(L.T("msg.url_empty"), ToastKind.Error);
                return;
            }

            using var testHost = CreateSpoolmanHost(url, withRetry: false);

            var defaultApi = testHost.Services.GetRequiredService<IDefaultApi>();
            var healthResult = await defaultApi.HealthHealthGetAsync();

            if (healthResult.TryOk(out _)) Toasts.Show(L.T("msg.conn_ok"), ToastKind.Success, true);
            else Toasts.Show(L.T("msg.conn_failed", healthResult.RawContent), ToastKind.Error, true);
        }
        catch (TaskCanceledException)
        {
            Toasts.Show(L.T("msg.conn_timeout"), ToastKind.Error, true);
        }
        catch (HttpRequestException)
        {
            Toasts.Show(L.T("msg.conn_unreachable"), ToastKind.Error, true);
        }
        catch (UriFormatException)
        {
            Toasts.Show(L.T("msg.invalid_url"), ToastKind.Error, true);
        }
        catch (Exception ex)
        {
            Logger.LogDebug("Test Spoolman URL failed: {Message}", ex.Message);
            Toasts.Show(L.T("msg.conn_failed", ex.Message), ToastKind.Error, true);
        }
    }

    private async Task TestBambuddyUrlAsync()
    {
        try
        {
            var url = Vm.BambuddyUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                Toasts.Show(L.T("msg.url_empty"), ToastKind.Error);
                return;
            }

            var (ok, error) = await BambuddyManager.TestConnectionAsync(url, Vm.BambuddyApiKey);

            if (ok) Toasts.Show(L.T("msg.conn_ok"), ToastKind.Success, true);
            else Toasts.Show(L.T("msg.conn_failed", error), ToastKind.Error, true);
        }
        catch (Exception ex)
        {
            Logger.LogDebug("Test Bambuddy URL failed: {Message}", ex.Message);
            Toasts.Show(L.T("msg.conn_failed", ex.Message), ToastKind.Error, true);
        }
    }

    #endregion

    public override void Dispose()
    {
        apiHost?.Dispose();
        base.Dispose();
    }
}
