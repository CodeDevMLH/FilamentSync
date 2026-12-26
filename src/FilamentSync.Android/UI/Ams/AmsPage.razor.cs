using Bambuddy.Api.Model;
using BambuMan.Components.Common;
using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Resolvers;
using BambuMan.UI.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace BambuMan.UI.Ams;

public partial class AmsPage
{
    [Parameter] public int? InitialSpoolId { get; set; }

    [Inject] private ScannerService Scanner { get; set; } = null!;
    [Inject] private IInventoryBackendResolver Backends { get; set; } = null!;
    [Inject] private ToastService Toasts { get; set; } = null!;
    [Inject] private IJSRuntime Js { get; set; } = null!;
    [Inject] private ILogger<AmsPage> Logger { get; set; } = null!;

    private ElementReference ptrElement;
    private DotNetObjectReference<AmsPage>? ptrDotNetRef;
    private bool ptrInitialized;

    private List<SpoolResponse> spools = [];
    private List<BambuddyManager.PrinterItem> printers = [];
    private Dictionary<(int AmsId, int TrayId), BambuddyManager.AmsSlotInfo> slotMap = [];
    private string search = string.Empty;
    private int selectedSpoolId;
    private int selectedPrinterId;
    private int selectedAmsId;
    private int selectedTrayId;

    private bool assigning;
    private bool waitingForTagTap;
    private string? errorMessage;
    private string? successMessage;
    private string? infoMessage;

    private bool IsBambuddy => SettingsPage.GetInventoryBackend() == InventoryBackend.Bambuddy;

    private SpoolResponse? SelectedSpool => spools.FirstOrDefault(s => s.Id == selectedSpoolId);

    private IReadOnlyList<CustomSelect.SelectOption> PrinterOptions =>
        printers.Select(p => new CustomSelect.SelectOption(p.Id.ToString(), p.Name)).ToList();

    private IReadOnlyList<CustomSelect.SelectOption> AmsUnitOptions =>
    [
        new("0", "AMS 1"),
        new("1", "AMS 2"),
        new("2", "AMS 3"),
        new("3", "AMS 4"),
        new("255", L.T("custom_tag.external_spool"))
    ];

    private IEnumerable<SpoolResponse> FilteredSpools => string.IsNullOrWhiteSpace(search)
        ? spools
        : spools.Where(s => SpoolLabel(s).Contains(search, StringComparison.OrdinalIgnoreCase)
                            || s.Id.ToString().Contains(search));

    protected override async Task OnInitializedAsync()
    {
        Scanner.AmsTagTapped += OnAmsTagTapped;
        if (IsBambuddy) await LoadDataAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (IsBambuddy && !ptrInitialized)
        {
            ptrInitialized = true;
            ptrDotNetRef = DotNetObjectReference.Create(this);
            try
            {
                await Js.InvokeVoidAsync("bambuman.initPullToRefresh", ptrElement, ptrDotNetRef);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Pull-to-refresh init skipped");
            }
        }
    }

    [JSInvokable]
    public async Task OnPullRefreshAsync()
    {
        await LoadDataAsync();
        await InvokeAsync(StateHasChanged);
    }

    private async Task LoadDataAsync()
    {
        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        errorMessage = null;
        infoMessage = null;

        try
        {
            if (!bambuddy.IsInitialized) await bambuddy.Init();

            var (loadedSpools, spoolErr) = await bambuddy.ListActiveSpoolsDetailedAsync();
            spools = loadedSpools.OrderByDescending(s => s.Id).ToList();
            var (loadedPrinters, printerErr) = await bambuddy.ListPrintersDetailedAsync();
            printers = loadedPrinters;

            if (!string.IsNullOrWhiteSpace(spoolErr))
                errorMessage = spoolErr;
            else if (!string.IsNullOrWhiteSpace(printerErr))
                errorMessage = printerErr;
            else if (printers.Count == 0)
                infoMessage = L.T("ams.no_printers");

            if (InitialSpoolId.HasValue && spools.Any(s => s.Id == InitialSpoolId.Value))
                selectedSpoolId = InitialSpoolId.Value;
            else if (spools.Count > 0 && selectedSpoolId == 0)
                selectedSpoolId = spools[0].Id;

            if (printers.Count > 0 && (selectedPrinterId == 0 || !printers.Any(p => p.Id == selectedPrinterId)))
                selectedPrinterId = printers[0].Id;

            await LoadSlotsAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading Bambuddy printers/spools for AMS");
            errorMessage = ex.Message;
        }
    }

    private async Task OnPrinterChangedAsync(string value)
    {
        if (!int.TryParse(value, out var id) || id == selectedPrinterId) return;
        selectedPrinterId = id;
        await LoadSlotsAsync();
    }

    private async Task LoadSlotsAsync()
    {
        if (selectedPrinterId <= 0 || Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy)
        {
            slotMap = [];
            return;
        }

        slotMap = await bambuddy.GetPrinterAmsSlotsAsync(selectedPrinterId);
    }

    private BambuddyManager.AmsSlotInfo? GetSlot(int amsId, int trayId) =>
        slotMap.TryGetValue((amsId, trayId), out var info) ? info : null;

    private void StartTapToSelect()
    {
        errorMessage = null;
        successMessage = null;
        infoMessage = null;
        waitingForTagTap = true;
        Scanner.BeginAmsTagSelection();
    }

    private void CancelTapToSelect()
    {
        waitingForTagTap = false;
        Scanner.CancelAmsTagSelection();
    }

    private void OnAmsTagTapped(SpoolResponse? matched, string uid)
    {
        _ = InvokeAsync(() =>
        {
            waitingForTagTap = false;

            if (matched != null)
            {
                if (!spools.Any(s => s.Id == matched.Id)) spools.Insert(0, matched);
                selectedSpoolId = matched.Id;
                var msg = L.T("ams.tap_matched", matched.Id, SpoolLabel(matched));
                infoMessage = msg;
                Toasts.Show(msg, ToastKind.Success);
            }
            else
            {
                errorMessage = L.T("ams.tap_not_in_bambuddy", uid);
                Toasts.Show(errorMessage, ToastKind.Error, true);
            }

            StateHasChanged();
        });
    }

    private async Task AssignToAmsAsync()
    {
        if (SelectedSpool == null || selectedPrinterId <= 0) return;
        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        assigning = true;
        errorMessage = null;
        successMessage = null;

        try
        {
            var trayId = selectedAmsId == 255 ? 254 : selectedTrayId;
            var (ok, error) = await bambuddy.AssignSpoolToAmsSlotAsync(SelectedSpool.Id, selectedPrinterId, selectedAmsId, trayId);
            if (ok)
            {
                successMessage = L.T("custom_tag.assigned_ok", SelectedSpool.Id);
                Toasts.Show(successMessage, ToastKind.Success);
                await LoadSlotsAsync();
            }
            else
            {
                errorMessage = error ?? L.T("msg.bambuddy_not_connected");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error assigning spool to AMS");
            errorMessage = ex.Message;
        }
        finally
        {
            assigning = false;
        }
    }

    private static string SpoolLabel(SpoolResponse s)
    {
        var parts = new[] { s.Brand, s.Material, s.Subtype, s.ColorName }.Where(x => !string.IsNullOrWhiteSpace(x));
        return string.Join(" ", parts);
    }

    private static string SwatchCss(SpoolResponse s)
    {
        var raw = (s.Rgba ?? string.Empty).Trim().TrimStart('#');
        if (raw.Length >= 6 && raw[..6].All(Uri.IsHexDigit)) return $"#{raw[..6]}";
        return "#64748B";
    }

    public override void Dispose()
    {
        Scanner.AmsTagTapped -= OnAmsTagTapped;
        if (waitingForTagTap) Scanner.CancelAmsTagSelection();
        if (ptrInitialized)
        {
            ptrInitialized = false;
            _ = DisposePullToRefreshAsync();
        }
        ptrDotNetRef?.Dispose();
        ptrDotNetRef = null;
        base.Dispose();
    }

    private async Task DisposePullToRefreshAsync()
    {
        try
        {
            await Js.InvokeVoidAsync("bambuman.disposePullToRefresh");
        }
        catch
        {
            // WebView may already be disposed during navigation/shutdown.
        }
    }
}
