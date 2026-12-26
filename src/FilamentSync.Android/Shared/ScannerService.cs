using Bambuddy.Api.Model;
using BambuMan.Interfaces;
using BambuMan.Shared.Enums;
using BambuMan.Shared.Interfaces;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Models;
using BambuMan.Shared.Nfc;
using BambuMan.Shared.Resolvers;
using BambuMan.Shared.Services;
using BambuMan.UI.Main;
using BambuMan.UI.Settings;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using LogLevel = BambuMan.Shared.Enums.LogLevel;

namespace BambuMan
{
    /// <summary>
    /// Wires NFC and the inventory backends to the scan page state. A singleton rather than page code, because Blazor
    /// pages are rebuilt on every navigation while tag reads and backend events must keep flowing into the same state.
    /// </summary>
    public class ScannerService
    {
        private readonly MainPageViewModel viewModel;
        private readonly IInventoryBackendResolver backends;
        private readonly ILogger<ScannerService> logger;
        private readonly IToneGenerator? toneGenerator;
        private readonly IInvokeIndent invokeIndent;
        private readonly TagApiService tagApiService;
        private readonly IFilamentOverrideService filamentOverrides;
        private readonly FilamentCatalogService catalogService;
        private readonly ToastService toasts;
        private bool localNetworkDeniedShown;

        // Active standalone NFC tag write mode (/tag-write).
        private bool waitingForTagWrite;
        private OpenSpoolPayload? pendingOpenSpoolPayload;
        private BarcodeFilamentMatch? pendingCreateInBambuddy;
        private string? pendingCreateLocation;

        // Active AMS tag-tap selection mode (/ams).
        private bool waitingForAmsTag;

        /// <summary>Raised after a custom NFC tag write operation finishes (ok, message).</summary>
        public event Action<bool, string>? CustomTagOperationCompleted;

        /// <summary>Raised when a tag is tapped while AMS selection mode is active (matchedSpool, uid).</summary>
        public event Action<SpoolResponse?, string>? AmsTagTapped;

        public bool IsWaitingForCustomTag => waitingForTagWrite;

        public bool IsWaitingForAmsTag => waitingForAmsTag;

        public ScannerService(MainPageViewModel viewModel, IInventoryBackendResolver backends, ILogger<ScannerService> logger, IToneGenerator toneGenerator, IInvokeIndent invokeIndent, TagApiService tagApiService, IFilamentOverrideService filamentOverrides, FilamentCatalogService catalogService, ToastService toasts)
        {
            this.viewModel = viewModel;
            this.backends = backends;
            this.logger = logger;
            this.toneGenerator = toneGenerator;
            this.invokeIndent = invokeIndent;
            this.tagApiService = tagApiService;
            this.filamentOverrides = filamentOverrides;
            this.catalogService = catalogService;
            this.toasts = toasts;

            this.filamentOverrides.LogAction = async void (level, message) =>
            {
                try
                {
                    await viewModel.AddLog(level, message);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error in FilamentOverrideService");
                }
            };
            this.tagApiService.LogAction = async void (level, message) =>
            {
                try
                {
                    await viewModel.AddLog(level, message);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error in TagApiService");
                }
            };

            // Subscribed for the app's lifetime: this service is a singleton, so there is no page to unsubscribe with.
            foreach (var manager in backends.All)
            {
                manager.OnStatusChanged += ManagerOnStatusChanged;
                manager.OnLogMessage += ManagerOnLogMessage;
                manager.OnShowMessage += ManagerOnShowMessage;
                manager.OnShowWarning += ManagerOnShowWarning;
                manager.OnPlayErrorTone += ManagerOnPlayErrorTone;
                manager.OnSpoolFound += ManagerOnSpoolFound;
                manager.OnSpoolInfoRead += ManagerOnSpoolInfoRead;
                manager.OnLocationsLoaded += ManagerOnLocationsLoaded;
            }

            viewModel.PropertyChanged += ViewModel_PropertyChanged;
            NoBackend.OnSpoolsChanged += NoBackendOnSpoolsChanged;
        }

        /// <summary>Raised with true when a read spool should take keyboard focus, false when the edit card closes.</summary>
        public event Action<bool>? SpoolEditFocusRequested;

        public MainPageViewModel ViewModel => viewModel;

        public BaseManager ActiveManager => backends.Resolve(SettingsPage.GetInventoryBackend());

        private NoBackendManager NoBackend => (NoBackendManager)backends.Resolve(InventoryBackend.NoBackend);

        /// <summary>
        /// Called whenever the scan page is shown: re-reads settings (they may have just changed), connects the
        /// selected backend and (re)starts NFC listening.
        /// </summary>
        public async Task ActivateAsync()
        {
            await ApplySettingsAsync();
            await InitializeBackendsAsync();
            await SetupNfcAsync();
            await RefreshFilamentOverridesAsync().ConfigureAwait(false);
        }

        #region Manager events

        private async void ManagerOnPlayErrorTone()
        {
            try
            {
                if (toneGenerator != null) await toneGenerator.PlayAlarmTone();
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in ManagerOnPlayErrorTone");
            }
        }

        private void ManagerOnSpoolFound(SpoolFound found, BambuFilamentInfo info)
        {
            // On the main thread, so the inventory counter is updated before HasInventoryItems is read back from it.
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    viewModel.InventorySpool(found, info);

                    // A backend that can't save edits shows the info card from OnSpoolInfoRead instead.
                    if (!ActiveManager.CanEditSpools) return;

                    viewModel.ShowSpool(found, info);

                    if (viewModel.ShowKeyboardOnSpoolRead) SpoolEditFocusRequested?.Invoke(true);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error in ManagerOnSpoolFound");
                }
            });
        }

        private void ManagerOnSpoolInfoRead(SpoolDisplayInfo info)
        {
            try
            {
                // Where the spool can be edited, the edit card from OnSpoolFound takes its place.
                if (ActiveManager.CanEditSpools) return;

                viewModel.ShowReadOnlySpool(info);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in ManagerOnSpoolInfoRead");
            }
        }

        private async void ManagerOnShowMessage(bool isError, string message)
        {
            try
            {
                await viewModel.ClearMessages();

                if (isError)
                {
                    await viewModel.ShowErrorMessage(message);
                    toasts.Show(message, ToastKind.Error, true);
                }
                else await viewModel.ShowSuccessMessage(message);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in ManagerOnShowMessage");
            }
        }

        private async void ManagerOnShowWarning(string message)
        {
            try
            {
                await viewModel.ShowWarningMessage(message);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in ManagerOnShowWarning");
            }
        }

        private async void ManagerOnLogMessage(LogLevel level, string message)
        {
            try
            {
                await viewModel.AddLog(level, message);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in ManagerOnLogMessage");
            }
        }

        private async void ManagerOnStatusChanged()
        {
            try
            {
                var manager = ActiveManager;

                if (viewModel.SpoolmanConnecting && manager.Status == ManagerStatusType.Ready) await viewModel.ShowInfoMessage(L.T("msg.ready_to_read"));

                if (manager.Status >= ManagerStatusType.Ready) viewModel.SpoolmanConnecting = false;

                viewModel.BackendStatus = manager.Status;

                await viewModel.Validate(manager);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in ManagerOnStatusChanged");
            }
        }

        private void ManagerOnLocationsLoaded()
        {
            viewModel.ExistingLocations = ActiveManager.ExistingLocations;
        }

        private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainPageViewModel.OverrideLocationOnRead))
            {
                Preferences.Default.Set(SettingsPage.KeyOverrideLocationOnRead, viewModel.OverrideLocationOnRead);
                foreach (var manager in backends.All) manager.OverrideLocationOnRead = viewModel.OverrideLocationOnRead;
            }
        }

        #endregion

        #region Backends

        private async Task ApplySettingsAsync()
        {
            try
            {
                viewModel.ShowSpoolEdit = false;
                viewModel.ShowSpoolInfo = false;

                viewModel.ShowLogsOnMainPage = Preferences.Default.Get(SettingsPage.ShowLogsOnMainPage, false);
                viewModel.ShowKeyboardOnSpoolRead = Preferences.Default.Get(SettingsPage.ShowKeyboardOnSpoolRead, true);
                viewModel.FullTagScanAndUpload = Preferences.Default.Get(SettingsPage.FullTagScanAndUpload, false);

                var active = ActiveManager;
                var activeChanged = ConfigureBackends(active);

                viewModel.OverrideLocationOnRead = active.OverrideLocationOnRead;
                viewModel.ExistingLocations = active.ExistingLocations;
                viewModel.Backend = active.Backend;
                viewModel.BackendLabel = active.Backend.DisplayName();
                viewModel.BackendStatus = active.Status;
                UpdateEditCapabilities(active);
                viewModel.ShowLocalSpools = active.Backend == InventoryBackend.NoBackend;

                // Only show connecting animation if the active backend's config changed or it's not yet initialized
                if (activeChanged || !active.IsInitialized)
                {
                    viewModel.SpoolmanOk = false;
                    viewModel.SpoolmanConnecting = true;
                }

                await viewModel.Validate(active);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in scan page setup");
            }
        }

        /// <summary>Push current settings onto every backend; returns whether the ACTIVE backend's config changed (URL/key).</summary>
        private bool ConfigureBackends(BaseManager active)
        {
            var unknownFilamentEnabled = Preferences.Default.Get(SettingsPage.UnknownFilamentEnabled, true);
            var overrideLocationOnRead = Preferences.Default.Get(SettingsPage.KeyOverrideLocationOnRead, true);
            bool HasNetwork() => Connectivity.Current.NetworkAccess == NetworkAccess.Internet;

            var activeChanged = false;

            foreach (var manager in backends.All)
            {
                manager.AppVersion = BuildVersionModel.CurrentBuildVersion;
                manager.ShowLogs = true;
                manager.UnknownFilamentEnabled = unknownFilamentEnabled;
                manager.OverrideLocationOnRead = overrideLocationOnRead;
                manager.HasNetworkAccess = HasNetwork;
                manager.FilamentOverrides = filamentOverrides;

                var changed = false;

                switch (manager.Backend)
                {
                    case InventoryBackend.Spoolman:
                        var spoolmanUrl = Preferences.Default.Get(SettingsPage.KeySpoolmanUrl, string.Empty);
                        changed = spoolmanUrl != manager.ApiUrl;
                        manager.ApiUrl = spoolmanUrl;
                        break;

                    case InventoryBackend.Bambuddy when manager is BambuddyManager bambuddy:
                        var bambuddyUrl = Preferences.Default.Get(SettingsPage.KeyBambuddyUrl, string.Empty);
                        var bambuddyApiKey = Preferences.Default.Get(SettingsPage.KeyBambuddyApiKey, string.Empty);
                        var catalogSource = SettingsPage.GetFilamentCatalogSource();
                        var useColorCatalog = SettingsPage.GetUseBambuddyColorCatalog();
                        changed = bambuddyUrl != bambuddy.ApiUrl || bambuddyApiKey != bambuddy.ApiKey;
                        bambuddy.ApiUrl = bambuddyUrl;
                        bambuddy.ApiKey = bambuddyApiKey;
                        bambuddy.TagIdMode = SettingsPage.GetBambuddyTagIdMode();
                        bambuddy.UseBambuddyColorCatalog = useColorCatalog;
                        bambuddy.IncludeEmptyWeightInScan = SettingsPage.GetIncludeEmptyWeightInScan();
                        bambuddy.DefaultEmptyWeight = SettingsPage.GetDefaultEmptyWeight();
                        bambuddy.CatalogService = catalogService;
                        if (bambuddy.CatalogSource != catalogSource)
                        {
                            bambuddy.CatalogSource = catalogSource;
                            bambuddy.InvalidateCatalog();
                        }
                        if (changed) bambuddy.ResetInitialization();
                        break;

                    case InventoryBackend.NoBackend when manager is NoBackendManager noBackend:
                        // No url, no key — only whether scanned spools are kept on the device. Applied on its next Init.
                        noBackend.StoreSpoolsLocally = Preferences.Default.Get(SettingsPage.KeyStoreSpoolsLocally, false);
                        break;
                }

                if (manager.Backend == active.Backend) activeChanged = changed;
            }

            return activeChanged;
        }

        /// <summary>
        /// Connect the selected backend only. The others are configured and subscribed, but must not
        /// connect, log, or poll — a backend the user did not select never talks to its server.
        /// </summary>
        private async Task InitializeBackendsAsync()
        {
            var active = ActiveManager;

            foreach (var manager in backends.All)
            {
                if (manager.Backend != active.Backend) manager.StopHealthChecks();
            }

            try
            {
                // A server backend may live on the LAN — ask for local network access before connecting (Android 17+)
                if (active.Backend != InventoryBackend.NoBackend && !await LocalNetworkPermission.EnsureAsync() && !localNetworkDeniedShown)
                {
                    localNetworkDeniedShown = true;
                    logger.LogWarning("Local network permission denied");
                    toasts.Show(LocalNetworkPermission.DeniedMessage, ToastKind.Error, true);
                }

                await active.Init();
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error initializing {Backend}", active.Backend);
            }

            _ = active.RefreshLocationsAsync();

            // The device store only loads during Init, and whether spools can be edited depends on it.
            UpdateEditCapabilities(active);
            UpdateLocalSpools();
        }

        private void UpdateEditCapabilities(BaseManager active)
        {
            viewModel.ShowInventoryOptions = active.CanEditSpools;
            viewModel.EditFields = active.EditFields;
            viewModel.ExistingLocations = active.ExistingLocations;
        }

        /// <summary>
        /// Makes sure the no-backend spools reflect the "store spools locally" setting, for the spool pages, which can
        /// be opened straight from settings before the scan page has re-applied it.
        /// </summary>
        public async Task PrepareLocalInventoryAsync()
        {
            var noBackend = NoBackend;
            var storeLocally = Preferences.Default.Get(SettingsPage.KeyStoreSpoolsLocally, false);

            noBackend.StoreSpoolsLocally = storeLocally;

            if (!noBackend.IsInitialized || noBackend.IsStoreLoaded != storeLocally) await noBackend.Init();
        }

        #endregion

        #region Nfc Logic

        private async Task SetupNfcAsync()
        {
            try
            {
                // In order to support Mifare Classic 1K tags (read/write), you must set legacy mode to true.
                CrossNfc.Legacy = false;

                if (CrossNfc.IsSupported)
                {
                    viewModel.NfcIsEnabled = CrossNfc.Current.IsEnabled;
                    viewModel.NfcText = CrossNfc.Current.IsEnabled ? L.T("status.nfc_enabled") : L.T("status.nfc_disabled_short");

                    await viewModel.Validate(ActiveManager);

                    await AutoStartAsync().ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in NFC setup");
            }
        }

        /// <summary>
        /// Display an alert
        /// </summary>
        /// <param name="message">Message to be displayed</param>
        /// <param name="title">Alert title</param>
        /// <returns>The task to be performed</returns>
        private static Task ShowAlert(string message, string? title = null) =>
            MainThread.InvokeOnMainThreadAsync(() => Application.Current?.Windows.FirstOrDefault()?.Page?.DisplayAlertAsync(string.IsNullOrWhiteSpace(title) ? "NFC" : title, message, "OK") ?? Task.CompletedTask);

        /// <summary>
        /// Auto Start Listening
        /// </summary>
        /// <returns></returns>
        private async Task AutoStartAsync()
        {
            // Some delay to prevent Java.Lang.IllegalStateException "Foreground dispatch can only be enabled when your activity is resumed" on Android
            await Task.Delay(500);
            await BeginListening();
        }

        /// <summary>
        /// Task to safely start listening for NFC Tags
        /// </summary>
        /// <returns>The task to be performed</returns>
        private async Task BeginListening()
        {
            try
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    SubscribeEvents();
                    CrossNfc.Current.StartListening();
                });
            }
            catch (Exception ex)
            {
                await ShowAlert(ex.Message);
            }
        }

        /// <summary>
        /// Subscribe to the NFC events
        /// </summary>
        private void SubscribeEvents()
        {
            if (viewModel.EventsAlreadySubscribed) UnsubscribeEvents();

            viewModel.EventsAlreadySubscribed = true;

            CrossNfc.Current.FullTagScanAndUpload = viewModel.FullTagScanAndUpload;
            CrossNfc.Current.SilencePlatformSound = !SettingsPage.GetSoundOnScan();
            CrossNfc.Current.OnMessageReceived += Current_OnMessageReceived;
            CrossNfc.Current.OnTagDiscovered += Current_OnTagDiscovered;
            CrossNfc.Current.OnNfcStatusChanged += Current_OnNfcStatusChanged;
            CrossNfc.Current.OnTagListeningStatusChanged += Current_OnTagListeningStatusChanged;
            CrossNfc.Current.OnTagIntentReceived += Current_OnTagIntentReceived;
        }

        /// <summary>
        /// Unsubscribe from the NFC events
        /// </summary>
        private void UnsubscribeEvents()
        {
            CrossNfc.Current.OnMessageReceived -= Current_OnMessageReceived;
            CrossNfc.Current.OnTagDiscovered -= Current_OnTagDiscovered;
            CrossNfc.Current.OnNfcStatusChanged -= Current_OnNfcStatusChanged;
            CrossNfc.Current.OnTagListeningStatusChanged -= Current_OnTagListeningStatusChanged;
            CrossNfc.Current.OnTagIntentReceived -= Current_OnTagIntentReceived;

            viewModel.EventsAlreadySubscribed = false;
        }

        private static void PerformScanVibration()
        {
            if (!SettingsPage.GetVibrateOnScan()) return;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    if (HapticFeedback.Default.IsSupported)
                        HapticFeedback.Default.Perform(HapticFeedbackType.Click);
                    else if (Vibration.Default.IsSupported)
                        Vibration.Default.Vibrate(TimeSpan.FromMilliseconds(45));
                }
                catch
                {
                    // Ignore vibration errors on devices without a vibrator.
                }
            });
        }

        private async void Current_OnTagDiscovered(ITagInfo? tagInfo, bool format)
        {
            try
            {
                if (tagInfo == null || !waitingForTagWrite) return;
                var rawUid = NfcUtils.ByteArrayToHexString(tagInfo.Identifier);
                await HandleStandaloneTagWriteAsync(tagInfo, rawUid);
            }
            catch (Exception ex)
            {
                CancelCustomTagOperation();
                logger.LogError(ex, "Error in Current_OnTagDiscovered");
                CustomTagOperationCompleted?.Invoke(false, ex.Message);
            }
        }

        private void Current_OnTagIntentReceived(object? sender, EventArgs e) => CloseSpool();

        /// <summary>
        /// Event raised when Listener Status has changed
        /// </summary>
        /// <param name="isListening"></param>
        private void Current_OnTagListeningStatusChanged(bool isListening) => viewModel.DeviceIsListening = isListening;

        /// <summary>
        /// Event raised when NFC Status has changed
        /// </summary>
        /// <param name="isEnabled">NFC status</param>
        private async void Current_OnNfcStatusChanged(bool isEnabled)
        {
            try
            {
                viewModel.NfcIsEnabled = isEnabled;
                viewModel.NfcText = isEnabled ? L.T("status.nfc_enabled") : L.T("status.nfc_disabled_short");

                await viewModel.Validate(ActiveManager);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error on Current_OnNfcStatusChanged");
            }
        }

        /// <summary>
        /// Event raised when a NDEF message is received
        /// </summary>
        /// <param name="tagInfo">Received <see cref="ITagInfo"/></param>
        private async void Current_OnMessageReceived(ITagInfo? tagInfo)
        {
            try
            {
                if (tagInfo == null)
                {
                    await ShowAlert(L.T("msg.no_tag_found"));
                    return;
                }

                // Customized serial number
                var identifier = tagInfo.Identifier;
                var serialNumber = NfcUtils.ByteArrayToHexString(identifier, ":");
                var rawUid = NfcUtils.ByteArrayToHexString(identifier);
                var title = !string.IsNullOrWhiteSpace(serialNumber) ? $"Tag [{serialNumber}]" : "Tag Info";

                // 1) Standalone OpenSpool tag writing (/tag-write).
                if (waitingForTagWrite)
                {
                    await HandleStandaloneTagWriteAsync(tagInfo, rawUid);
                    return;
                }

                // 2) AMS tap-to-select spool (/ams).
                if (waitingForAmsTag)
                {
                    await HandleAmsTagTapAsync(tagInfo, rawUid);
                    return;
                }

                if (tagInfo is BambuFilamentInfo bambuFilamentInfo)
                {
                    PerformScanVibration();
#if DEBUG
                    await viewModel.AddLog(LogLevel.Information, $"Nfc read time: {bambuFilamentInfo.ReadTime:0.###}ms");
#endif

                    var json = JsonConvert.SerializeObject(bambuFilamentInfo, Formatting.Indented);
                    await viewModel.AddLog(LogLevel.Information, json);

                    await InventorySpoolAsync(bambuFilamentInfo);
                    return;
                }

                // Non-Bambu NFC tag (e.g. custom NTAG213/215/216 OpenSpool tag linked in Bambuddy): try matching by tag_uid.
                if (ActiveManager is BambuddyManager activeBambuddy && !string.IsNullOrWhiteSpace(rawUid))
                {
                    var customSpool = await activeBambuddy.FindSpoolByCustomTagAsync(rawUid);
                    if (customSpool != null)
                    {
                        PerformScanVibration();
                        var label = string.Join(" ", new[] { customSpool.Brand, customSpool.Material, customSpool.Subtype, customSpool.ColorName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                        var targetLoc = Preferences.Default.Get(SettingsPage.KeyDefaultLocation, string.Empty).Trim();
                        if (activeBambuddy.OverrideLocationOnRead && !string.IsNullOrEmpty(targetLoc) &&
                            !string.Equals(customSpool.StorageLocation?.Trim(), targetLoc, StringComparison.OrdinalIgnoreCase))
                        {
                            var (moved, _, moveErr) = await activeBambuddy.UpdateSpoolByIdAsync(customSpool.Id, location: targetLoc);
                            if (moved)
                            {
                                var movedMsg = L.T("msg.location_updated", targetLoc, $"#{customSpool.Id} {label}");
                                await viewModel.ShowSuccessMessage(movedMsg);
                                toasts.Show(movedMsg, ToastKind.Success);
                                return;
                            }
                            if (!string.IsNullOrWhiteSpace(moveErr))
                                await viewModel.AddLog(LogLevel.Warning, $"Location update for #{customSpool.Id} failed: {moveErr}");
                        }

                        await viewModel.ShowSuccessMessage($"#{customSpool.Id}: {label}");
                        toasts.Show($"#{customSpool.Id}: {label}", ToastKind.Success);
                        return;
                    }

                    if (OpenSpoolTagHelper.TryParse(tagInfo, out var openSpool) && openSpool != null)
                    {
                        PerformScanVibration();
                        var label = $"{openSpool.Brand} {openSpool.Type} #{openSpool.ColorHex}".Trim();
                        await viewModel.ShowInfoMessage($"OpenSpool ({rawUid}): {label}");
                        return;
                    }
                }

                if (tagInfo is MifareReadFailure failure)
                {
                    // Counts and the phone's MIFARE feature flag only, so the logs tell an unsupported phone from a
                    // tag moved away mid-read. No keys or tag ids.
                    logger.LogWarning("MIFARE read failed ({Reason}): {SectorsAuthenticated}/{SectorCount} sectors authenticated, {BlocksRead} blocks read, com.nxp.mifare: {HasMifareFeature}",
                        failure.Reason, failure.SectorsAuthenticated, failure.SectorCount, failure.BlocksRead, failure.HasMifareFeature);
                    await viewModel.AddLog(LogLevel.Warning, failure.ToString());

                    await viewModel.ShowErrorMessage(failure.IsAuthenticationUnsupported
                        ? L.T("msg.mifare_unsupported")
                        : L.T("msg.mifare_interrupted"));

                    if (toneGenerator != null) await toneGenerator.PlayAlarmTone();
                }
                else if (!tagInfo.IsSupported)
                {
                    await viewModel.ShowErrorMessage(L.T("msg.tag_read_error"));
                    if (toneGenerator != null) await toneGenerator.PlayAlarmTone();
                }
                else if (tagInfo.IsEmpty)
                {
                    await viewModel.ShowErrorMessage(L.T("msg.empty_tag"));
                }
                else if (tagInfo.Records is { Length: > 0 })
                {
                    var first = tagInfo.Records.FirstOrDefault(x => x != null);
                    if (first != null) await ShowAlert(GetMessage(first), title);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error in Current_OnMessageReceived");
            }
        }

        /// <summary>Inventory a read tag against the active backend with the configured defaults, then upload it if opted in.</summary>
        private async Task InventorySpoolAsync(BambuFilamentInfo info)
        {
            var rawBuyDate = Preferences.Default.Get(SettingsPage.KeyDefaultBuyDate, string.Empty);
            var buyDate = DateTime.TryParseExact(rawBuyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exactDate)
                ? (DateTime?)exactDate
                : DateTime.TryParse(rawBuyDate, CultureInfo.CurrentCulture, out var fallbackDate) ? (DateTime?)fallbackDate : null;

            var rawPrice = Preferences.Default.Get(SettingsPage.KeyDefaultPrice, string.Empty);
            var defaultPrice = decimal.TryParse(rawPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var invPrice)
                ? (decimal?)invPrice
                : decimal.TryParse(rawPrice, NumberStyles.Any, NumberFormatInfo.CurrentInfo, out var curPrice) ? (decimal?)curPrice : null;

            string? defaultLotNr = Preferences.Default.Get(SettingsPage.KeyDefaultLotNr, string.Empty);
            string? defaultLocation = Preferences.Default.Get(SettingsPage.KeyDefaultLocation, string.Empty);

            await viewModel.ClearMessages();

            var active = ActiveManager;

            // Settings hides the defaults when read spools are only shown (no backend, not stored), so they must not
            // apply unseen either.
            if (active is NoBackendManager { CanEditSpools: false })
            {
                buyDate = null;
                defaultPrice = null;
                defaultLotNr = null;
                defaultLocation = null;
            }

            await active.InventorySpool(info, buyDate, defaultPrice, defaultLotNr, defaultLocation);

            if (viewModel.FullTagScanAndUpload)
            {
                var (_, rateLimited) = await tagApiService.UploadNfcTagAsync(info);
                if (rateLimited)
                {
                    await viewModel.ShowErrorMessage(L.T("msg.daily_limit"));
                }
            }
        }

        /// <summary>
        /// Returns the tag information from NDEF record
        /// </summary>
        /// <param name="record"><see cref="NfcNdefRecord"/></param>
        /// <returns>The tag information</returns>
        private static string GetMessage(NfcNdefRecord record)
        {
            var message = $"Message: {record.Message}";
            message += Environment.NewLine;
            message += $"RawMessage: {Encoding.UTF8.GetString(record.Payload ?? [])}";
            message += Environment.NewLine;
            message += $"Type: {record.TypeFormat}";

            if (string.IsNullOrWhiteSpace(record.MimeType)) return message;

            message += Environment.NewLine;
            message += $"MimeType: {record.MimeType}";

            return message;
        }

        #endregion

        #region Filament match overrides

        /// <summary>
        /// Ask the api whether it has newer per-SKU match corrections than this build. Best-effort: a failure
        /// leaves the compiled-in (or previously cached) set in place, so scanning is never blocked on it.
        /// </summary>
        private async Task RefreshFilamentOverridesAsync()
        {
            try
            {
                await filamentOverrides.RefreshAsync();
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Error refreshing filament overrides");
            }
        }

        #endregion

        #region Page actions

        [SuppressMessage("ReSharper", "StringLiteralTypo")]
        public async Task TestTagAsync()
        {
            try
            {
                var dataLongitudinal = "2gTK38sIBAAE7+LThEa8kEEwMC1NMgAAR0ZBMDAAAABQTEEAAAAAAAAAAAAAAAAAj6I0TjpCh4eHaUzx56HVOFBMQSBCYXNpYwAAAAAAAAAwf+L/6AMAAAAA4D8AAAAANwAIAAAAAADmAL4AAAAAAGO3Tm5QLYeHh2lFGA4vcBmsDYgT6APoAwAAQD/NzEw+QtwFeFsbQSeIqVoWefuLPwAAAADhGQAAAAAAAAAAAAAchlMhA/KHh4dp5M9qkeR4MjAyNF8wNl8yNl8wOF8xNzI0XzA2XzI2XzA4AAAAAAAAAAAASgEAAAAAAAAAAAAAZykp5/PQh4eHaaS4zo243AIAAgD/m/9UAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAF+u9l44qoeHh2np51tuCSMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAev+pvMiaHh4dp0FCv+tkSAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAjmBJcuM/h4eHaVDa8TNsrQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAO1IFbR3oYeHh2lFtqszHLkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADOyuVYGkOHh4dp8F4DumLQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA9Xu6vCQ4h4eHaQWtYR9eEAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAATrA8lD3R5t0jd6l9tYpY9AN14fVR1YeHh2kXqMRrgkfi4KYOllLMnFzvTEsVv2DVwhBPYzFqob4v9uijC1sYsONVFLpPkoyTQtKu5eKg4j/0i/iVXBmHh4dpiCQmh8D8g6NlNRrsnW2c5em5/4IX0jYy2URgH5mMlblvGrIEyw5/Cy5G6bdXsqi2uLya80TrtaGVFt1Zh4eHaZNsNxt9+YvngMmocr4e46/FWgBLtOIlLyqmHe/n+KESZaoZc2Hf4vUxXG9wVIwZduYMrop9KUKFr9cno4eHh2mpYUno1c00VJYxBPuSw99xZZGxy11f/qaOLVREyiciL+aia5vM9FBMdYgqsQryW13mfBqeQgR9Ji9/K2eHh4dpuOhd3XqRxHCRSMsncC4gVoJCTKkOq5xS28st7HD/+twihntY+XSzpCV3hGQPD7TfeMvBnFWYG7DP1SWhh4eHad6EsAwkoQ==";

                var obj = new BambuFilamentInfo();
                obj.ParseData(Convert.FromBase64String(dataLongitudinal));

                var objJsonEnc = JsonConvert.SerializeObject(obj, Formatting.Indented);
                await viewModel.AddLog(LogLevel.Information, objJsonEnc);

                await InventorySpoolAsync(obj);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error on Test button click");
            }
        }

        /// <summary>
        /// Wait for a writable NTAG213/215/216 tag to write an OpenSpool payload completely standalone.
        /// Optionally also creates the spool in Bambuddy and links the tag UID right after writing.
        /// </summary>
        public void BeginStandaloneTagWrite(OpenSpoolPayload payload, BarcodeFilamentMatch? createInBambuddy = null, string? location = null)
        {
            CancelAmsTagSelection();

            waitingForTagWrite = true;
            pendingOpenSpoolPayload = payload;
            pendingCreateInBambuddy = createInBambuddy;
            pendingCreateLocation = location;

            if (CrossNfc.IsSupported && CrossNfc.Current.IsWritingTagSupported)
                CrossNfc.Current.StartPublishing();
        }

        public void CancelCustomTagOperation()
        {
            waitingForTagWrite = false;
            pendingOpenSpoolPayload = null;
            pendingCreateInBambuddy = null;
            pendingCreateLocation = null;

            if (CrossNfc.IsSupported) CrossNfc.Current.StopPublishing();
        }

        public void BeginAmsTagSelection()
        {
            CancelCustomTagOperation();
            waitingForAmsTag = true;
        }

        public void CancelAmsTagSelection()
        {
            waitingForAmsTag = false;
        }

        private async Task HandleStandaloneTagWriteAsync(ITagInfo tagInfo, string rawUid)
        {
            var payload = pendingOpenSpoolPayload;
            var toCreate = pendingCreateInBambuddy;
            var location = pendingCreateLocation;

            try
            {
                if (payload == null)
                {
                    CancelCustomTagOperation();
                    return;
                }

                if (!tagInfo.IsWritable)
                {
                    CancelCustomTagOperation();
                    CustomTagOperationCompleted?.Invoke(false, L.T("tag.not_writable"));
                    return;
                }

                var requiredBytes = OpenSpoolTagHelper.EstimateNdefBytes(payload);
                if (tagInfo.Capacity > 0 && tagInfo.Capacity < requiredBytes)
                {
                    CancelCustomTagOperation();
                    CustomTagOperationCompleted?.Invoke(false, L.T("tag.too_small", tagInfo.Capacity, requiredBytes));
                    return;
                }

                CrossNfc.Current.PublishMessage(OpenSpoolTagHelper.CreateWritableTagInfo(payload));
                PerformScanVibration();

                if (toCreate != null && ActiveManager is BambuddyManager bambuddy)
                {
                    if (!bambuddy.IsInitialized) await bambuddy.Init();

                    var created = await bambuddy.CreateSpoolsFromBarcodeAsync(toCreate, null, location, null, 1);
                    if (created.Count > 0)
                    {
                        var spool = created[0];
                        var (linked, _, linkErr) = await bambuddy.LinkCustomTagAsync(spool.Id, rawUid, "openspool");
                        CancelCustomTagOperation();

                        if (linked)
                            CustomTagOperationCompleted?.Invoke(true, L.T("tag.written_and_linked", spool.Id, rawUid));
                        else
                            CustomTagOperationCompleted?.Invoke(true, $"{L.T("tag.written_only", rawUid)} ({linkErr})");
                        return;
                    }
                }

                CancelCustomTagOperation();
                CustomTagOperationCompleted?.Invoke(true, L.T("tag.written_only", rawUid));
            }
            catch (Exception ex)
            {
                CancelCustomTagOperation();
                logger.LogError(ex, "Error writing standalone OpenSpool NFC tag");
                CustomTagOperationCompleted?.Invoke(false, ex.Message);
            }
        }

        private async Task HandleAmsTagTapAsync(ITagInfo tagInfo, string rawUid)
        {
            waitingForAmsTag = false;
            PerformScanVibration();

            try
            {
                if (ActiveManager is not BambuddyManager bambuddy)
                {
                    AmsTagTapped?.Invoke(null, rawUid);
                    return;
                }

                if (!bambuddy.IsInitialized) await bambuddy.Init();

                SpoolResponse? matched;
                string displayUid;

                if (tagInfo is BambuFilamentInfo bambu)
                {
                    displayUid = !string.IsNullOrWhiteSpace(bambu.TrayUid) ? bambu.TrayUid : rawUid;
                    matched = await bambuddy.FindSpoolByAnyTagAsync(bambu.TrayUid, bambu.SerialNumber ?? rawUid);
                }
                else
                {
                    displayUid = rawUid;
                    matched = await bambuddy.FindSpoolByAnyTagAsync(null, rawUid);
                }

                AmsTagTapped?.Invoke(matched, displayUid);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error matching NFC tag for AMS assignment");
                AmsTagTapped?.Invoke(null, rawUid);
            }
        }

        /// <summary>One-tap helper to move the currently open scanned spool to a quick target location (e.g. "Lager").</summary>
        public async Task<(bool ok, string? error)> QuickMoveCurrentSpoolToLocationAsync(string targetLocation)
        {
            var trimmed = targetLocation?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) return (false, null);

            viewModel.SpoolEdit.Location = trimmed;

            if (ActiveManager is BambuddyManager bambuddy)
            {
                var (ok, error) = await bambuddy.QuickMoveCurrentSpoolAsync(trimmed);
                if (ok) CloseSpool();
                return (ok, error);
            }

            var saved = await SaveSpoolAsync();
            return (saved, null);
        }

        public void CloseSpool()
        {
            viewModel.ShowSpoolEdit = false;
            viewModel.ShowSpoolInfo = false;

            SpoolEditFocusRequested?.Invoke(false);
        }

        /// <summary>Validates and writes the edit card back to the active backend; false leaves the card open with its errors.</summary>
        public async Task<bool> SaveSpoolAsync()
        {
            try
            {
                await viewModel.ClearMessages();

                if (!viewModel.SpoolEdit.Validate()) return false;

                await ActiveManager.UpdateCurrentSpoolAsync(viewModel.SpoolEdit.ToInput());

                CloseSpool();
                return true;
            }
            catch (Exception ex)
            {
                await viewModel.AddLog(LogLevel.Error, "Error on save changes. " + ex.Message);
                logger.LogError(ex, "Error on spool save changes");
                return false;
            }
        }

        public async Task ClearInventoryAsync()
        {
            try
            {
                viewModel.ClearInventory();

                // Without the device store the scanned spools are this session's batch, the same the counter shows,
                // so clearing it starts a fresh export too. Stored spools are only removed from the list page.
                if (ActiveManager is NoBackendManager { IsStoreLoaded: false } noBackend) await noBackend.ClearSpoolsAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in ClearInventoryAsync");
            }
        }

        public async Task ExportLogsAsync()
        {
            try
            {
                if (viewModel.Logs.Count == 0) return;

                var fileName = $"FilamentSync-logs-{DateTime.Now:yyyy-MM-dd_HHmmss}.txt";
                var path = Path.Combine(FileSystem.CacheDirectory, fileName);
                var content = string.Join(Environment.NewLine, viewModel.Logs.Select(x => x.Content)) + Environment.NewLine;

                await File.WriteAllTextAsync(path, content, Encoding.UTF8);

                await Share.Default.RequestAsync(new ShareFileRequest
                {
                    Title = L.T("logs.download"),
                    File = new ShareFile(path, "text/plain")
                });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in ExportLogsAsync");
                toasts.Show(ex.Message, ToastKind.Error, true);
            }
        }

        #endregion

        #region Local spools

        private void NoBackendOnSpoolsChanged() => UpdateLocalSpools();

        private void UpdateLocalSpools()
        {
            var noBackend = NoBackend;
            var stored = noBackend.IsStoreLoaded;
            var count = noBackend.Spools.Count;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                viewModel.LocalSpoolsStored = stored;
                viewModel.LocalSpoolsCount = count;
                viewModel.LocalSpoolsText = stored ? "Stored spools" : "Scanned spools";
            });
        }

        public async Task ExportCsvAsync()
        {
            try
            {
                var spools = NoBackend.Spools;

                if (spools.Count == 0)
                {
                    await viewModel.ShowInfoMessage("There are no spools to export yet.");
                    return;
                }

                var path = Path.Combine(FileSystem.CacheDirectory, LocalSpoolCsv.FileName(DateTime.Now));

                await using (var stream = File.Create(path)) LocalSpoolCsv.Write(stream, spools);

                await Share.Default.RequestAsync(new ShareFileRequest
                {
                    Title = "Export spools",
                    File = new ShareFile(path, "text/csv")
                });
            }
            catch (Exception ex)
            {
                await viewModel.ShowErrorMessage("Export failed. See logs.");
                logger.LogError(ex, "Error in ExportCsvAsync");
            }
        }

        private static readonly FilePickerFileType CsvFileType = new(new Dictionary<DevicePlatform, IEnumerable<string>>
        {
            // Android file managers label .csv inconsistently, so accept the usual spellings.
            { DevicePlatform.Android, ["text/csv", "text/comma-separated-values", "application/csv", "application/vnd.ms-excel", "text/plain"] }
        });

        public async Task ImportCsvAsync()
        {
            try
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Import spools CSV", FileTypes = CsvFileType });

                if (file == null) return;

                LocalSpoolCsvReadResult result;

                await using (var stream = await file.OpenReadAsync()) result = LocalSpoolCsv.Read(stream);

                foreach (var error in result.Errors) await viewModel.AddLog(LogLevel.Warning, $"{file.FileName}: {error}");

                if (result.Spools.Count == 0)
                {
                    await viewModel.ShowErrorMessage($"No spools imported from {file.FileName}. {result.Errors.FirstOrDefault()}");
                    return;
                }

                var (added, updated) = await NoBackend.ImportSpoolsAsync(result.Spools);

                var message = $"Imported {added} new and {updated} existing spools.";
                if (result.Errors.Count > 0) message += $" {result.Errors.Count} rows skipped, see logs.";

                await viewModel.ShowSuccessMessage(message);

                // The import can be started from the spool list too, where the scan page banner isn't visible.
                toasts.Show(message, ToastKind.Success, true);
            }
            catch (Exception ex)
            {
                await viewModel.ShowErrorMessage("Import failed. See logs.");
                toasts.Show("Import failed. See logs.", ToastKind.Error, true);
                logger.LogError(ex, "Error in ImportCsvAsync");
            }
        }

        #endregion
    }
}
