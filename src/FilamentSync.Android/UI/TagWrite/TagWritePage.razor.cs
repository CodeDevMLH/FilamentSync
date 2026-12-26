using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Models;
using BambuMan.Shared.Nfc;
using BambuMan.Shared.Services;
using BambuMan.UI.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;

namespace BambuMan.UI.TagWrite;

public partial class TagWritePage
{
    [Inject] private ScannerService Scanner { get; set; } = null!;
    [Inject] private QrScanService QrScan { get; set; } = null!;
    [Inject] private FilamentCatalogService CatalogService { get; set; } = null!;
    [Inject] private ToastService Toasts { get; set; } = null!;
    [Inject] private ILogger<TagWritePage> Logger { get; set; } = null!;

    // Standalone OpenSpool fields
    private string brand = "Generic";
    private string material = "PLA";
    private string? subtype;
    private string? colorName;
    private string colorHex = "00AE42";
    private int? nozzleMin = 190;
    private int? nozzleMax = 230;
    private int labelWeight = 1000;

    // Optional NTAG213 compact mode (off by default) & optional Bambuddy auto-create
    private bool compactNtag213;
    private bool alsoCreateInBambuddy = true;

    // Quick prefill via DB search or Barcode
    private string dbQuery = string.Empty;
    private List<BarcodeFilamentMatch> dbResults = [];
    private bool searchingDb;
    private bool dbSearched;
    private bool lookingUpBarcode;

    // NFC write status
    private bool waitingForTag;
    private string? errorMessage;
    private string? successMessage;
    private string? infoMessage;

    private bool IsBambuddy => SettingsPage.GetInventoryBackend() == InventoryBackend.Bambuddy;

    private string ColorPickerValue
    {
        get
        {
            var raw = (colorHex ?? "FFFFFF").Trim().TrimStart('#');
            if (raw.Length >= 6 && raw[..6].All(Uri.IsHexDigit)) return $"#{raw[..6]}";
            return "#FFFFFF";
        }
        set
        {
            var hex = (value ?? "#FFFFFF").Trim().TrimStart('#').ToUpperInvariant();
            if (hex.Length == 6) colorHex = hex;
        }
    }

    private OpenSpoolPayload CurrentPayload => OpenSpoolTagHelper.CreatePayload(
        material: material,
        colorHexOrRgba: colorHex,
        brand: brand,
        minTemp: nozzleMin,
        maxTemp: nozzleMax,
        subtype: subtype,
        compactForNtag213: compactNtag213);

    private int EstimatedBytes => OpenSpoolTagHelper.EstimateNdefBytes(CurrentPayload);

    private bool FitsNtag213 => EstimatedBytes <= OpenSpoolTagHelper.Ntag213CapacityBytes;

    private string SizePillKind
    {
        get
        {
            if (FitsNtag213) return "success";
            if (compactNtag213) return "error";
            return "info";
        }
    }

    private string SizeStatusText
    {
        get
        {
            var bytes = EstimatedBytes;
            if (bytes <= OpenSpoolTagHelper.Ntag213CapacityBytes)
                return L.T("tag.size_ok_213", bytes);
            if (compactNtag213)
                return L.T("tag.size_too_large", bytes);
            return L.T("tag.size_ok_215", bytes);
        }
    }

    protected override void OnInitialized()
    {
        Scanner.CustomTagOperationCompleted += OnTagWriteCompleted;
    }

    private async Task FillFromBarcodeAsync()
    {
        errorMessage = null;
        infoMessage = null;

        try
        {
            var scanned = await QrScan.ScanAsync(requireUrl: false);
            if (string.IsNullOrWhiteSpace(scanned)) return;

            lookingUpBarcode = true;
            StateHasChanged();
            await Task.Yield();

            var source = SettingsPage.GetFilamentCatalogSource();
            var match = await CatalogService.LookupBarcodeAsync(scanned.Trim(), source);
            if (match != null)
            {
                ApplyCatalogMatch(match);
                infoMessage = L.T("barcode.found", match.Source ?? source.DisplayName());
            }
            else
            {
                infoMessage = L.T("barcode.not_found");
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error scanning barcode for tag prefill");
            errorMessage = ex.Message;
        }
        finally
        {
            lookingUpBarcode = false;
        }
    }

    private async Task SearchCatalogAsync()
    {
        if (string.IsNullOrWhiteSpace(dbQuery))
        {
            dbResults = [];
            dbSearched = false;
            return;
        }

        searchingDb = true;
        errorMessage = null;
        await Task.Yield();

        try
        {
            var source = SettingsPage.GetFilamentCatalogSource();
            dbResults = await CatalogService.SearchCatalogAsync(dbQuery, source, limit: 20);
            dbSearched = true;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error searching filament catalog");
            errorMessage = ex.Message;
        }
        finally
        {
            searchingDb = false;
        }
    }

    private void ApplyCatalogMatch(BarcodeFilamentMatch match)
    {
        if (!string.IsNullOrWhiteSpace(match.Brand)) brand = match.Brand;
        if (!string.IsNullOrWhiteSpace(match.Material)) material = match.Material;
        subtype = match.Subtype;
        colorName = match.ColorName;
        if (!string.IsNullOrWhiteSpace(match.Rgba))
        {
            var clean = match.Rgba.Trim().TrimStart('#');
            colorHex = clean.Length >= 6 ? clean[..6].ToUpperInvariant() : clean.ToUpperInvariant();
        }
        nozzleMin = match.NozzleTempMin ?? nozzleMin;
        nozzleMax = match.NozzleTempMax ?? nozzleMax;
        labelWeight = match.LabelWeight > 0 ? match.LabelWeight : 1000;

        dbResults = [];
        dbSearched = false;
        dbQuery = string.Empty;
    }

    private void StartWriteTag()
    {
        errorMessage = null;
        successMessage = null;
        infoMessage = null;

        var payload = CurrentPayload;
        BarcodeFilamentMatch? spoolToCreate = null;
        string? defaultLocation = null;

        if (IsBambuddy && alsoCreateInBambuddy)
        {
            var hex6 = payload.ColorHex;
            spoolToCreate = new BarcodeFilamentMatch
            {
                Brand = brand.Trim(),
                Material = material.Trim(),
                Subtype = string.IsNullOrWhiteSpace(subtype) ? null : subtype.Trim(),
                ColorName = string.IsNullOrWhiteSpace(colorName) ? $"#{hex6}" : colorName.Trim(),
                Rgba = $"{hex6}FF",
                LabelWeight = labelWeight > 0 ? labelWeight : 1000,
                CoreWeight = SettingsPage.GetDefaultEmptyWeight(),
                NozzleTempMin = nozzleMin,
                NozzleTempMax = nozzleMax
            };
            defaultLocation = Preferences.Default.Get(SettingsPage.KeyDefaultLocation, string.Empty);
        }

        waitingForTag = true;
        Scanner.BeginStandaloneTagWrite(payload, spoolToCreate, defaultLocation);
    }

    private void CancelWaiting()
    {
        waitingForTag = false;
        Scanner.CancelCustomTagOperation();
    }

    private void OnTagWriteCompleted(bool ok, string message)
    {
        _ = InvokeAsync(() =>
        {
            waitingForTag = false;
            if (ok)
            {
                successMessage = message;
                errorMessage = null;
                Toasts.Show(message, ToastKind.Success);
            }
            else
            {
                errorMessage = message;
                Toasts.Show(message, ToastKind.Error, true);
            }

            StateHasChanged();
        });
    }

    private static string MatchSwatchCss(BarcodeFilamentMatch m)
    {
        var raw = (m.Rgba ?? string.Empty).Trim().TrimStart('#');
        if (raw.Length >= 6 && raw[..6].All(Uri.IsHexDigit)) return $"#{raw[..6]}";
        return "#64748B";
    }

    private static string MatchLabel(BarcodeFilamentMatch m)
    {
        var parts = new[] { m.Brand, m.Material, m.Subtype, m.ColorName }.Where(x => !string.IsNullOrWhiteSpace(x));
        return string.Join(" ", parts);
    }

    public override void Dispose()
    {
        Scanner.CustomTagOperationCompleted -= OnTagWriteCompleted;
        if (waitingForTag) Scanner.CancelCustomTagOperation();
        base.Dispose();
    }
}
