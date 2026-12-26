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

namespace BambuMan.UI.Inventory;

public partial class InventoryPage
{
    private const string AllLocationsValue = "__all__";
    private const string NoLocationValue = "__none__";

    [Inject] private IInventoryBackendResolver Backends { get; set; } = null!;
    [Inject] private ToastService Toasts { get; set; } = null!;
    [Inject] private IJSRuntime Js { get; set; } = null!;
    [Inject] private ILogger<InventoryPage> Logger { get; set; } = null!;

    private ElementReference ptrElement;
    private DotNetObjectReference<InventoryPage>? ptrDotNetRef;
    private bool ptrInitialized;

    private List<SpoolResponse> spools = [];
    private string[] knownLocations = [];
    private string search = string.Empty;
    private string locationFilter = AllLocationsValue;
    private bool loading;
    private bool saving;
    private string? errorMessage;

    // Inline editor state
    private int? expandedSpoolId;
    private decimal? editGrossWeight;
    private string? editLocation;

    // Confirmation dialog state
    private SpoolResponse? pendingConfirmSpool;
    private bool pendingConfirmIsDelete;

    // Inline AMS assignment modal state
    private SpoolResponse? amsModalSpool;
    private List<BambuddyManager.PrinterItem> amsPrinters = [];
    private Dictionary<(int AmsId, int TrayId), BambuddyManager.AmsSlotInfo> amsSlots = [];
    private int amsPrinterId;
    private int amsUnitId;
    private int amsTrayId;
    private bool amsLoading;
    private bool amsAssigning;
    private string? amsError;

    private IReadOnlyList<CustomSelect.SelectOption> AmsPrinterOptions =>
        amsPrinters.Select(p => new CustomSelect.SelectOption(p.Id.ToString(), p.Name)).ToList();

    private static IReadOnlyList<CustomSelect.SelectOption> AmsUnitOptions =>
    [
        new("0", "AMS 1"),
        new("1", "AMS 2"),
        new("2", "AMS 3"),
        new("3", "AMS 4"),
        new("255", L.T("custom_tag.external_spool"))
    ];

    private bool IsBambuddy => SettingsPage.GetInventoryBackend() == InventoryBackend.Bambuddy;

    private string QuickLocationTarget
    {
        get
        {
            var configured = Preferences.Default.Get(SettingsPage.KeyDefaultLocation, string.Empty).Trim();
            if (!string.IsNullOrEmpty(configured)) return configured;
            return L.Current == AppLanguage.German ? "Lager" : "Storage";
        }
    }

    private IReadOnlyList<CustomSelect.SelectOption> LocationOptions
    {
        get
        {
            var list = new List<CustomSelect.SelectOption>
            {
                new(AllLocationsValue, L.T("common.all_locations")),
                new(NoLocationValue, L.T("common.no_location"))
            };

            var distinct = spools
                .Select(s => s.StorageLocation?.Trim())
                .Concat(knownLocations)
                .Where(l => !string.IsNullOrEmpty(l))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(l => l, StringComparer.OrdinalIgnoreCase);

            foreach (var loc in distinct)
                list.Add(new CustomSelect.SelectOption(loc!, loc!));

            return list;
        }
    }

    private IEnumerable<SpoolResponse> FilteredSpools => spools.Where(s =>
    {
        if (locationFilter == NoLocationValue && !string.IsNullOrWhiteSpace(s.StorageLocation)) return false;
        if (locationFilter != AllLocationsValue && locationFilter != NoLocationValue
            && !string.Equals(s.StorageLocation?.Trim(), locationFilter, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(search)) return true;

        var q = search.Trim();
        return SpoolTitle(s).Contains(q, StringComparison.OrdinalIgnoreCase)
               || (s.StorageLocation?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || (s.TrayUuid?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || (s.TagUid?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || s.Id.ToString().Contains(q);
    });

    protected override async Task OnInitializedAsync()
    {
        if (IsBambuddy) await LoadAsync();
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
        await LoadAsync(showFullSpinner: false);
        await InvokeAsync(StateHasChanged);
    }

    private async Task LoadAsync(bool showFullSpinner = true)
    {
        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        if (showFullSpinner) loading = true;
        errorMessage = null;

        try
        {
            if (!bambuddy.IsInitialized) await bambuddy.Init();
            var (loaded, err) = await bambuddy.ListActiveSpoolsDetailedAsync();
            spools = loaded.OrderByDescending(s => s.Id).ToList();
            if (!string.IsNullOrWhiteSpace(err)) errorMessage = err;
            await bambuddy.RefreshLocationsAsync();
            knownLocations = bambuddy.ExistingLocations;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading Bambuddy inventory");
            errorMessage = ex.Message;
        }
        finally
        {
            loading = false;
        }
    }

    private void ToggleExpand(SpoolResponse spool)
    {
        if (expandedSpoolId == spool.Id)
        {
            expandedSpoolId = null;
            return;
        }

        expandedSpoolId = spool.Id;
        var label = spool.LabelWeight ?? 1000;
        var core = spool.CoreWeight ?? BambuddyManager.CoreWeight;
        var used = spool.WeightUsed ?? 0;
        editGrossWeight = Math.Max(0, Math.Round(label + core - used, 0));
        editLocation = spool.StorageLocation ?? string.Empty;
    }

    private async Task SaveEditAsync(SpoolResponse spool)
    {
        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        saving = true;
        errorMessage = null;

        try
        {
            var (ok, updated, error) = await bambuddy.UpdateSpoolByIdAsync(
                spool.Id,
                grossWeight: editGrossWeight,
                coreWeight: spool.CoreWeight ?? BambuddyManager.CoreWeight,
                labelWeight: spool.LabelWeight ?? 1000,
                location: editLocation ?? string.Empty);

            if (ok && updated != null)
            {
                ReplaceSpool(updated);
                expandedSpoolId = null;
                Toasts.Show(L.T("inv.updated_ok", spool.Id), ToastKind.Success);
            }
            else
            {
                errorMessage = error ?? L.T("msg.bambuddy_not_connected");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error updating Bambuddy spool #{Id}", spool.Id);
            errorMessage = ex.Message;
        }
        finally
        {
            saving = false;
        }
    }

    private async Task QuickMoveAsync(SpoolResponse spool)
    {
        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        saving = true;
        errorMessage = null;

        try
        {
            var target = QuickLocationTarget;
            var (ok, updated, error) = await bambuddy.UpdateSpoolByIdAsync(spool.Id, location: target);

            if (ok && updated != null)
            {
                ReplaceSpool(updated);
                editLocation = target;
                Toasts.Show(L.T("msg.location_updated", target, SpoolTitle(spool)), ToastKind.Success);
            }
            else
            {
                errorMessage = error ?? L.T("msg.bambuddy_not_connected");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error moving Bambuddy spool #{Id}", spool.Id);
            errorMessage = ex.Message;
        }
        finally
        {
            saving = false;
        }
    }

    private void RequestArchive(SpoolResponse spool)
    {
        pendingConfirmSpool = spool;
        pendingConfirmIsDelete = false;
    }

    private void RequestDelete(SpoolResponse spool)
    {
        pendingConfirmSpool = spool;
        pendingConfirmIsDelete = true;
    }

    private void CancelConfirm() => pendingConfirmSpool = null;

    private async Task ConfirmPendingActionAsync()
    {
        var spool = pendingConfirmSpool;
        var isDelete = pendingConfirmIsDelete;
        pendingConfirmSpool = null;

        if (spool == null || Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        saving = true;
        errorMessage = null;

        try
        {
            var (ok, error) = isDelete
                ? await bambuddy.DeleteSpoolAsync(spool.Id)
                : await bambuddy.ArchiveSpoolDetailedAsync(spool.Id);

            if (ok)
            {
                spools.RemoveAll(s => s.Id == spool.Id);
                if (expandedSpoolId == spool.Id) expandedSpoolId = null;
                Toasts.Show(L.T(isDelete ? "inv.deleted_ok" : "inv.archived_ok", spool.Id), ToastKind.Success);
            }
            else
            {
                errorMessage = error ?? L.T("msg.bambuddy_not_connected");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error {Action} Bambuddy spool #{Id}", isDelete ? "deleting" : "archiving", spool.Id);
            errorMessage = ex.Message;
        }
        finally
        {
            saving = false;
        }
    }

    private async Task OpenAmsModalAsync(SpoolResponse spool)
    {
        amsModalSpool = spool;
        amsError = null;
        amsLoading = true;
        amsSlots = [];

        if (Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy)
        {
            amsLoading = false;
            return;
        }

        try
        {
            if (!bambuddy.IsInitialized) await bambuddy.Init();
            var (printers, err) = await bambuddy.ListPrintersDetailedAsync();
            amsPrinters = printers;

            if (!string.IsNullOrWhiteSpace(err))
                amsError = err;
            else if (amsPrinters.Count == 0)
                amsError = L.T("ams.no_printers");
            else
            {
                if (amsPrinterId == 0 || !amsPrinters.Any(p => p.Id == amsPrinterId))
                    amsPrinterId = amsPrinters[0].Id;
                amsSlots = await bambuddy.GetPrinterAmsSlotsAsync(amsPrinterId);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error opening AMS modal for spool #{Id}", spool.Id);
            amsError = ex.Message;
        }
        finally
        {
            amsLoading = false;
        }
    }

    private async Task OnAmsPrinterChangedAsync(string value)
    {
        if (!int.TryParse(value, out var id) || id == amsPrinterId) return;
        amsPrinterId = id;
        if (Backends.Resolve(InventoryBackend.Bambuddy) is BambuddyManager bambuddy)
            amsSlots = await bambuddy.GetPrinterAmsSlotsAsync(amsPrinterId);
    }

    private BambuddyManager.AmsSlotInfo? GetAmsSlot(int amsId, int trayId) =>
        amsSlots.TryGetValue((amsId, trayId), out var info) ? info : null;

    private void CloseAmsModal() => amsModalSpool = null;

    private async Task ConfirmAmsAssignAsync()
    {
        var spool = amsModalSpool;
        if (spool == null || amsPrinterId <= 0 || Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

        amsAssigning = true;
        amsError = null;

        try
        {
            var trayId = amsUnitId == 255 ? 254 : amsTrayId;
            var (ok, err) = await bambuddy.AssignSpoolToAmsSlotAsync(spool.Id, amsPrinterId, amsUnitId, trayId);
            if (ok)
            {
                amsModalSpool = null;
                Toasts.Show(L.T("custom_tag.assigned_ok", spool.Id), ToastKind.Success);
            }
            else
            {
                amsError = err ?? L.T("msg.bambuddy_not_connected");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error assigning spool #{Id} to AMS from modal", spool.Id);
            amsError = ex.Message;
        }
        finally
        {
            amsAssigning = false;
        }
    }

    private void ReplaceSpool(SpoolResponse updated)
    {
        var idx = spools.FindIndex(s => s.Id == updated.Id);
        if (idx >= 0) spools[idx] = updated;
    }

    private static string SpoolTitle(SpoolResponse s)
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

    private static (int Remaining, int Total, int Percent) RemainingStats(SpoolResponse s)
    {
        var total = Math.Max(1, s.LabelWeight ?? 1000);
        var used = (int)Math.Round(s.WeightUsed ?? 0);
        var rem = Math.Clamp(total - used, 0, total);
        var pct = (int)Math.Round(rem * 100.0 / total);
        return (rem, total, pct);
    }

    private static bool HasTag(SpoolResponse s) =>
        !string.IsNullOrWhiteSpace(s.TrayUuid) || !string.IsNullOrWhiteSpace(s.TagUid);

    public override void Dispose()
    {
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
