using Bambuddy.Api.Model;
using BambuMan.Shared.Enums;
using BambuMan.Shared.Interfaces;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Models;
using BambuMan.Shared.Nfc;
using BambuMan.Shared.Resolvers;
using BambuMan.Shared.Services;
using LogLevel = BambuMan.Shared.Enums.LogLevel;

namespace FilamentSync.Desktop.Services;

public record LogEntry(DateTime Timestamp, LogLevel Level, string Message);

public sealed class DesktopScannerService : IDisposable
{
    private readonly DesktopSettingsService settingsService;
    private readonly IInventoryBackendResolver backends;
    private readonly FilamentCatalogService catalogService;
    private readonly IFilamentOverrideService filamentOverrides;
    private readonly PcscNfcReader nfcReader;
    private readonly DesktopToastService toasts;

    private readonly List<LogEntry> logs = [];
    private BarcodeFilamentMatch? pendingCreateInBambuddy;
    private string? pendingCreateLocation;
    private bool waitingForAmsTag;

    public event Action? StateChanged;
    public event Action<bool, string>? TagWriteCompleted;
    public event Action<SpoolResponse?, string>? AmsTagTapped;

    public IReadOnlyList<LogEntry> Logs
    {
        get { lock (logs) return logs.ToList(); }
    }

    public bool ReaderConnected { get; private set; }
    public string ReaderStatus { get; private set; } = string.Empty;
    public bool Connecting { get; private set; }
    public ManagerStatusType BackendStatus { get; private set; } = ManagerStatusType.Initializing;

    public string? ErrorMessage { get; private set; }
    public string? WarningMessage { get; private set; }
    public string? SuccessMessage { get; private set; }
    public string? InfoMessage { get; private set; }

    public SpoolFound? ActiveSpool { get; private set; }
    public BambuFilamentInfo? ActiveSpoolTag { get; private set; }
    public SpoolDisplayInfo? ReadOnlySpoolInfo { get; private set; }
    public decimal? EditWeight { get; set; }
    public decimal? EditEmptyWeight { get; set; }
    public decimal? EditPrice { get; set; }
    public string? EditLocation { get; set; }
    public int SessionScanCount { get; private set; }

    public bool IsWaitingForTagWrite => nfcReader.IsWaitingToWrite;
    public bool IsWaitingForAmsTag => waitingForAmsTag;

    public BaseManager ActiveManager => backends.Resolve(settingsService.Current.InventoryBackend);

    public DesktopScannerService(
        DesktopSettingsService settingsService,
        IInventoryBackendResolver backends,
        FilamentCatalogService catalogService,
        IFilamentOverrideService filamentOverrides,
        PcscNfcReader nfcReader,
        DesktopToastService toasts)
    {
        this.settingsService = settingsService;
        this.backends = backends;
        this.catalogService = catalogService;
        this.filamentOverrides = filamentOverrides;
        this.nfcReader = nfcReader;
        this.toasts = toasts;

        foreach (var manager in backends.All)
        {
            manager.OnStatusChanged += OnManagerStatusChanged;
            manager.OnLogMessage += (lvl, msg) => AddLog(lvl, msg);
            manager.OnShowMessage += OnManagerShowMessage;
            manager.OnShowWarning += OnManagerShowWarning;
            manager.OnSpoolFound += OnManagerSpoolFound;
            manager.OnSpoolInfoRead += OnManagerSpoolInfoRead;
        }

        nfcReader.OnLogMessage += (lvl, msg) => AddLog(lvl, msg);
        nfcReader.OnReaderStatusChanged += (ok, status) =>
        {
            ReaderConnected = ok;
            ReaderStatus = status;
            Notify();
        };
        nfcReader.OnBambuTagRead += info => _ = HandleBambuTagAsync(info);
        nfcReader.OnCustomTagUidRead += uid => _ = HandleCustomTagUidAsync(uid);
        nfcReader.OnTagWriteCompleted += (ok, msg, uid) => _ = HandleTagWriteFinishedAsync(ok, msg, uid);

        settingsService.SettingsChanged += () => _ = ApplyAndConnectAsync();
    }

    public async Task InitializeAsync()
    {
        nfcReader.PreferredReader = settingsService.Current.PreferredNfcReader;
        nfcReader.Start();
        await ApplyAndConnectAsync();
        _ = filamentOverrides.RefreshAsync();
    }

    public string[] GetAvailableNfcReaders() => nfcReader.ListAvailableReaders();

    public bool ReconnectNfcReader()
    {
        nfcReader.PreferredReader = settingsService.Current.PreferredNfcReader;
        var ok = nfcReader.Start();
        Notify();
        return ok;
    }

    public async Task ApplyAndConnectAsync()
    {
        var s = settingsService.Current;
        var active = ActiveManager;

        if (!string.Equals(nfcReader.PreferredReader ?? string.Empty, s.PreferredNfcReader ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            nfcReader.PreferredReader = s.PreferredNfcReader;
            nfcReader.Start();
        }

        foreach (var manager in backends.All)
        {
            manager.ShowLogs = true;
            manager.UnknownFilamentEnabled = s.UnknownFilamentEnabled;
            manager.OverrideLocationOnRead = s.OverrideLocationOnRead;
            manager.HasNetworkAccess = () => true;
            manager.FilamentOverrides = filamentOverrides;

            if (manager.Backend != active.Backend) manager.StopHealthChecks();

            switch (manager)
            {
                case BambuddyManager bambuddy:
                    var changed = bambuddy.ApiUrl != s.BambuddyUrl || bambuddy.ApiKey != s.BambuddyApiKey;
                    var colorCatalogTurnedOn = !bambuddy.UseBambuddyColorCatalog && s.UseBambuddyColorCatalog;
                    bambuddy.ApiUrl = s.BambuddyUrl;
                    bambuddy.ApiKey = s.BambuddyApiKey;
                    bambuddy.TagIdMode = s.BambuddyTagIdMode;
                    bambuddy.UseBambuddyColorCatalog = s.UseBambuddyColorCatalog;
                    bambuddy.IncludeEmptyWeightInScan = s.IncludeEmptyWeightInScan;
                    bambuddy.DefaultEmptyWeight = Math.Max(0, s.DefaultEmptyWeight);
                    bambuddy.CatalogService = catalogService;
                    if (bambuddy.CatalogSource != s.FilamentCatalogSource)
                    {
                        bambuddy.CatalogSource = s.FilamentCatalogSource;
                        bambuddy.InvalidateCatalog();
                    }
                    if (colorCatalogTurnedOn) bambuddy.InvalidateColorCatalog();
                    if (changed) bambuddy.ResetInitialization();
                    break;

                case SpoolmanManager spoolman:
                    spoolman.ApiUrl = s.SpoolmanUrl;
                    break;

                case NoBackendManager noBackend:
                    noBackend.StoreSpoolsLocally = s.StoreSpoolsLocally;
                    break;
            }
        }

        Connecting = true;
        BackendStatus = active.Status;
        Notify();

        try
        {
            await active.Init();
            _ = active.RefreshLocationsAsync();
        }
        catch (Exception ex)
        {
            AddLog(LogLevel.Error, $"Backend init failed: {ex.Message}");
            ErrorMessage = ex.Message;
        }
        finally
        {
            Connecting = false;
            BackendStatus = active.Status;
            Notify();
        }
    }

    public void BeginStandaloneTagWrite(OpenSpoolPayload payload, BarcodeFilamentMatch? createInBambuddy, string? location)
    {
        waitingForAmsTag = false;
        pendingCreateInBambuddy = createInBambuddy;
        pendingCreateLocation = location;
        nfcReader.BeginWriteOpenSpool(payload);
        Notify();
    }

    public void CancelTagWrite()
    {
        pendingCreateInBambuddy = null;
        pendingCreateLocation = null;
        nfcReader.CancelWrite();
        Notify();
    }

    public void BeginAmsTagSelection()
    {
        CancelTagWrite();
        waitingForAmsTag = true;
        Notify();
    }

    public void CancelAmsTagSelection()
    {
        waitingForAmsTag = false;
        Notify();
    }

    public async Task<bool> SaveSpoolEditAsync()
    {
        if (ActiveSpool == null) return false;
        try
        {
            var input = new SpoolEditInput(
                Weight: EditWeight,
                EmptyWeight: EditEmptyWeight,
                Price: EditPrice,
                BuyDate: ActiveSpool.BuyDate,
                LotNr: ActiveSpool.LotNr,
                Location: EditLocation);
            await ActiveManager.UpdateCurrentSpoolAsync(input);
            CloseSpool();
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            toasts.Show(ex.Message, ToastKind.Error, true);
            Notify();
            return false;
        }
    }

    public async Task<bool> QuickMoveCurrentSpoolAsync(string location)
    {
        var trimmed = location.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        EditLocation = trimmed;

        if (ActiveManager is BambuddyManager bambuddy)
        {
            var (ok, error) = await bambuddy.QuickMoveCurrentSpoolAsync(trimmed);
            if (ok)
            {
                CloseSpool();
                return true;
            }

            ErrorMessage = error;
            if (!string.IsNullOrWhiteSpace(error)) toasts.Show(error, ToastKind.Error, true);
            Notify();
            return false;
        }

        return await SaveSpoolEditAsync();
    }

    public void CloseSpool()
    {
        ActiveSpool = null;
        ActiveSpoolTag = null;
        ReadOnlySpoolInfo = null;
        Notify();
    }

    public void ClearLogs()
    {
        lock (logs) logs.Clear();
        Notify();
    }

    private async Task HandleBambuTagAsync(BambuFilamentInfo info)
    {
        try
        {
            if (waitingForAmsTag)
            {
                waitingForAmsTag = false;
                SpoolResponse? matched = null;
                if (ActiveManager is BambuddyManager bambuddy)
                {
                    if (!bambuddy.IsInitialized) await bambuddy.Init();
                    matched = await bambuddy.FindSpoolByAnyTagAsync(info.TrayUid, info.SerialNumber);
                }
                AmsTagTapped?.Invoke(matched, info.TrayUid ?? info.SerialNumber ?? string.Empty);
                Notify();
                return;
            }

            var s = settingsService.Current;
            await ActiveManager.InventorySpool(info, s.DefaultBuyDate, s.DefaultPrice, s.DefaultLotNr, s.DefaultLocation);
        }
        catch (Exception ex)
        {
            AddLog(LogLevel.Error, "Error handling Bambu NFC tag: " + ex.Message);
            ErrorMessage = ex.Message;
            Notify();
        }
    }

    private async Task HandleCustomTagUidAsync(string rawUid)
    {
        try
        {
            if (waitingForAmsTag)
            {
                waitingForAmsTag = false;
                SpoolResponse? matched = null;
                if (ActiveManager is BambuddyManager bambuddy)
                {
                    if (!bambuddy.IsInitialized) await bambuddy.Init();
                    matched = await bambuddy.FindSpoolByAnyTagAsync(null, rawUid);
                }
                AmsTagTapped?.Invoke(matched, rawUid);
                Notify();
                return;
            }

            if (ActiveManager is BambuddyManager activeBambuddy)
            {
                var found = await activeBambuddy.FindSpoolByCustomTagAsync(rawUid);
                if (found != null)
                {
                    var label = string.Join(" ", new[] { found.Brand, found.Material, found.Subtype, found.ColorName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    var targetLoc = settingsService.Current.DefaultLocation?.Trim();
                    if (activeBambuddy.OverrideLocationOnRead && !string.IsNullOrEmpty(targetLoc) &&
                        !string.Equals(found.StorageLocation?.Trim(), targetLoc, StringComparison.OrdinalIgnoreCase))
                    {
                        var (moved, _, moveErr) = await activeBambuddy.UpdateSpoolByIdAsync(found.Id, location: targetLoc);
                        if (moved)
                        {
                            SuccessMessage = L.T("msg.location_updated", targetLoc, $"#{found.Id} {label}");
                            ErrorMessage = null;
                            toasts.Show(SuccessMessage, ToastKind.Success);
                            Notify();
                            return;
                        }
                        if (!string.IsNullOrWhiteSpace(moveErr))
                            AddLog(LogLevel.Warning, $"Location update for #{found.Id} failed: {moveErr}");
                    }

                    SuccessMessage = $"#{found.Id}: {label}";
                    ErrorMessage = null;
                    toasts.Show(SuccessMessage, ToastKind.Success);
                    Notify();
                }
                else
                {
                    InfoMessage = L.T("ams.tap_not_in_bambuddy", rawUid);
                    Notify();
                }
            }
        }
        catch (Exception ex)
        {
            AddLog(LogLevel.Error, "Error handling custom NFC tag: " + ex.Message);
        }
    }

    private async Task HandleTagWriteFinishedAsync(bool ok, string msg, string? rawUid)
    {
        var toCreate = pendingCreateInBambuddy;
        var loc = pendingCreateLocation;
        pendingCreateInBambuddy = null;
        pendingCreateLocation = null;

        if (ok && toCreate != null && !string.IsNullOrEmpty(rawUid) && ActiveManager is BambuddyManager bambuddy)
        {
            try
            {
                if (!bambuddy.IsInitialized) await bambuddy.Init();
                var created = await bambuddy.CreateSpoolsFromBarcodeAsync(toCreate, null, loc, null, 1);
                if (created.Count > 0)
                {
                    var spool = created[0];
                    var (linked, _, linkErr) = await bambuddy.LinkCustomTagAsync(spool.Id, rawUid, "openspool");
                    msg = linked ? L.T("tag.written_and_linked", spool.Id, rawUid) : $"{msg} ({linkErr})";
                }
            }
            catch (Exception ex)
            {
                msg = $"{msg} ({ex.Message})";
            }
        }

        TagWriteCompleted?.Invoke(ok, msg);
        Notify();
    }

    private void OnManagerStatusChanged()
    {
        BackendStatus = ActiveManager.Status;
        if (BackendStatus >= ManagerStatusType.Ready) Connecting = false;
        Notify();
    }

    private void OnManagerShowMessage(bool isError, string message)
    {
        WarningMessage = null;
        if (isError)
        {
            ErrorMessage = message;
            SuccessMessage = null;
            InfoMessage = null;
            toasts.Show(message, ToastKind.Error, true);
        }
        else
        {
            SuccessMessage = message;
            ErrorMessage = null;
            InfoMessage = null;
        }
        Notify();
    }

    private void OnManagerShowWarning(string message)
    {
        ErrorMessage = null;
        SuccessMessage = null;
        InfoMessage = null;
        WarningMessage = message;
        Notify();
    }

    private void OnManagerSpoolFound(SpoolFound found, BambuFilamentInfo info)
    {
        SessionScanCount++;
        if (!ActiveManager.CanEditSpools) return;

        ActiveSpool = found;
        ActiveSpoolTag = info;
        EditWeight = found.Weight;
        EditEmptyWeight = found.EmptyWeight;
        EditPrice = found.Price;
        EditLocation = found.Location;
        Notify();
    }

    private void OnManagerSpoolInfoRead(SpoolDisplayInfo info)
    {
        if (ActiveManager.CanEditSpools) return;
        ReadOnlySpoolInfo = info;
        Notify();
    }

    public void AddLog(LogLevel level, string message)
    {
        lock (logs)
        {
            logs.Insert(0, new LogEntry(DateTime.Now, level, message));
            if (logs.Count > 400) logs.RemoveRange(400, logs.Count - 400);
        }
        Notify();
    }

    private void Notify() => StateChanged?.Invoke();

    public void Dispose() => nfcReader.Dispose();
}
