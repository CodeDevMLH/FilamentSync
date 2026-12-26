using BambuMan.Components.Common;
using BambuMan.Interfaces;
using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Models;
using BambuMan.Shared.Resolvers;
using BambuMan.Shared.Services;
using BambuMan.UI.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using System.Globalization;

namespace BambuMan.UI.Main
{
    public partial class MainPage
    {
        /// <summary>The first visit redirects to settings when the server url is missing; later visits don't nag.</summary>
        private static bool startupChecked;

        private enum ScanTab { Nfc, Barcode }

        private ScanTab activeTab = ScanTab.Nfc;
        private SpoolEditForm? spoolEditForm;

        // Embedded Barcode scanner state
        private string barcodeInput = string.Empty;
        private BarcodeFilamentMatch barcodeEntry = new() { Material = "PLA", LabelWeight = 1000, CoreWeight = BambuddyManager.CoreWeight };
        private decimal? barcodePrice;
        private string? barcodeLocation;
        private string? barcodeNote;
        private int barcodeQuantity = 1;
        private bool lookingUpBarcode;
        private bool addingBarcode;
        private string? barcodeError;
        private string? barcodeSuccess;
        private string? barcodeInfo;
        private int? lastCreatedSpoolId;

        private static readonly IReadOnlyList<CustomSelect.SelectOption> EffectOptions =
        [
            new("", "-"),
            new("matte", "Matte"),
            new("silk", "Silk"),
            new("sparkle", "Sparkle"),
            new("galaxy", "Galaxy"),
            new("glow", "Glow"),
            new("wood", "Wood"),
            new("marble", "Marble"),
            new("metal", "Metal"),
            new("translucent", "Translucent"),
            new("gradient", "Gradient"),
            new("dual-color", "Dual Color"),
            new("tri-color", "Tri Color"),
            new("multicolor", "Multicolor")
        ];

        [Inject] private ScannerService Scanner { get; set; } = null!;
        [Inject] private InventoryService InventoryService { get; set; } = null!;
        [Inject] private IInventoryBackendResolver Backends { get; set; } = null!;
        [Inject] private QrScanService QrScan { get; set; } = null!;
        [Inject] private FilamentCatalogService CatalogService { get; set; } = null!;
        [Inject] private ToastService Toasts { get; set; } = null!;
        [Inject] private ISoftKeyboard SoftKeyboard { get; set; } = null!;
        [Inject] private IJSRuntime Js { get; set; } = null!;
        [Inject] private NavigationManager Navigation { get; set; } = null!;
        [Inject] private ILogger<MainPage> Logger { get; set; } = null!;

        private MainPageViewModel Vm => Scanner.ViewModel;

        private bool IsBambuddy => SettingsPage.GetInventoryBackend() == InventoryBackend.Bambuddy;

        private int SessionSpoolCount => InventoryService.Inventory.Sum(x => x.Quantity);

        private string QuickLocationTarget
        {
            get
            {
                var configured = Preferences.Default.Get(SettingsPage.KeyDefaultLocation, string.Empty).Trim();
                if (!string.IsNullOrEmpty(configured)) return configured;
                return L.Current == AppLanguage.German ? "Lager" : "Storage";
            }
        }

        private string BarcodeColorPickerValue
        {
            get
            {
                var raw = (barcodeEntry.Rgba ?? "FFFFFF").Trim().TrimStart('#');
                if (raw.Length >= 6 && raw[..6].All(Uri.IsHexDigit)) return $"#{raw[..6]}";
                return "#FFFFFF";
            }
            set
            {
                var hex = (value ?? "#FFFFFF").Trim().TrimStart('#').ToUpperInvariant();
                if (hex.Length == 6) barcodeEntry.Rgba = $"{hex}FF";
            }
        }

        /// <summary>The swatch for the edit card, built from the tag itself — the editable backends don't hand over a catalog match.</summary>
        private SpoolDisplayInfo? SpoolColors => Vm.SpoolTag == null ? null : SpoolDisplayInfo.From(Vm.SpoolTag, null);

        private string StatusDot => Vm switch
        {
            { SpoolmanConnecting: true } => "info",
            { ErrorMessage: not null } => "error",
            { NfcIsEnabled: false } => "caution",
            _ => "success"
        };

        private string StatusText => Vm switch
        {
            { SpoolmanConnecting: true } => L.T("status.connecting_to", Vm.BackendLabel),
            { ErrorMessage: not null } => L.T("status.needs_attention"),
            { NfcIsEnabled: false } => L.T("status.nfc_disabled"),
            _ => L.T("status.ready")
        };

        private string NfcStatus => Vm switch
        {
            { NfcIsEnabled: false } => "error",
            { DeviceIsListening: true } => "success",
            _ => "idle"
        };

        private (string Kind, string Text) BackendPill => Vm switch
        {
            { Backend: InventoryBackend.NoBackend } => ("primary", L.T("status.on_device")),
            { SpoolmanConnecting: true } => ("info", L.T("status.connecting")),
            { SpoolmanOk: true } => ("success", L.T("status.connected")),
            { BackendStatus: ManagerStatusType.ApiUrlMissing } => ("error", L.T("status.url_missing")),
            { BackendStatus: ManagerStatusType.CantConnectToApi } => ("error", L.T("status.unreachable")),
            _ => ("error", L.T("status.offline"))
        };

        protected override async Task OnInitializedAsync()
        {
            try
            {
                Observe(Vm);
                ObserveCollection(Vm.Logs);
                Observe(InventoryService);
                ObserveCollection(InventoryService.Inventory);

                var rawPrice = Preferences.Default.Get(SettingsPage.KeyDefaultPrice, string.Empty);
                barcodePrice = decimal.TryParse(rawPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var invPrice)
                    ? invPrice
                    : decimal.TryParse(rawPrice, NumberStyles.Any, NumberFormatInfo.CurrentInfo, out var curPrice) ? curPrice : null;
                barcodeLocation = Preferences.Default.Get(SettingsPage.KeyDefaultLocation, string.Empty);
                barcodeEntry.CoreWeight = SettingsPage.GetDefaultEmptyWeight();

                Scanner.SpoolEditFocusRequested += OnSpoolEditFocusRequested;

                if (!startupChecked)
                {
                    startupChecked = true;

                    if (SettingsPage.IsServerUrlMissing())
                    {
                        Navigation.NavigateTo("settings");
                        return;
                    }
                }

                await Scanner.ActivateAsync();
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Error in OnInitializedAsync");
            }
        }

        private async void OnSpoolEditFocusRequested(bool focus)
        {
            try
            {
                await InvokeAsync(() => ApplySpoolEditFocusAsync(focus));
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Error in OnSpoolEditFocusRequested");
            }
        }

        private async Task ApplySpoolEditFocusAsync(bool focus)
        {
            if (focus)
            {
                activeTab = ScanTab.Nfc;
                StateHasChanged();

                if (spoolEditForm == null) return;

                SoftKeyboard.Show();
                await spoolEditForm.FocusWeightAsync();
            }
            else
            {
                try
                {
                    await Js.InvokeVoidAsync("bambuman.blur");
                }
                catch (Exception e)
                {
                    Logger.LogError(e, "Error blurring the web view");
                }

                SoftKeyboard.Hide();
            }
        }

        private async Task SaveAsync()
        {
            await Scanner.SaveSpoolAsync();
        }

        private async Task QuickMoveToDefaultLocationAsync()
        {
            var target = QuickLocationTarget;
            var (ok, error) = await Scanner.QuickMoveCurrentSpoolToLocationAsync(target);
            if (ok) Toasts.Show(L.T("inv.move_to", target), ToastKind.Success);
            else if (!string.IsNullOrWhiteSpace(error)) Toasts.Show(error, ToastKind.Error, true);
        }

        private async Task ScanBarcodeAsync()
        {
            try
            {
                var scanned = await QrScan.ScanAsync(requireUrl: false);
                if (string.IsNullOrWhiteSpace(scanned)) return;

                // Show the scanned barcode in the input field and render the loading spinner immediately
                // before kicking off the database lookup.
                barcodeInput = scanned.Trim();
                lookingUpBarcode = true;
                barcodeError = null;
                barcodeSuccess = null;
                barcodeInfo = null;
                lastCreatedSpoolId = null;
                StateHasChanged();
                await Task.Yield();

                await LookupBarcodeAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error scanning barcode");
                barcodeError = ex.Message;
                lookingUpBarcode = false;
            }
        }

        private async Task LookupBarcodeAsync()
        {
            if (string.IsNullOrWhiteSpace(barcodeInput)) return;

            lookingUpBarcode = true;
            barcodeError = null;
            barcodeSuccess = null;
            barcodeInfo = null;
            lastCreatedSpoolId = null;
            await Task.Yield();

            try
            {
                var source = SettingsPage.GetFilamentCatalogSource();
                var match = await CatalogService.LookupBarcodeAsync(barcodeInput, source);

                if (match != null)
                {
                    barcodeEntry = match;
                    barcodeEntry.CoreWeight ??= SettingsPage.GetDefaultEmptyWeight();
                    barcodeInfo = L.T("barcode.found", match.Source ?? source.DisplayName());
                }
                else
                {
                    barcodeInfo = L.T("barcode.not_found");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error looking up barcode");
                barcodeError = ex.Message;
            }
            finally
            {
                lookingUpBarcode = false;
            }
        }

        private async Task AddBarcodeSpoolAsync()
        {
            if (!IsBambuddy || Backends.Resolve(InventoryBackend.Bambuddy) is not BambuddyManager bambuddy) return;

            addingBarcode = true;
            barcodeError = null;
            barcodeSuccess = null;

            try
            {
                if (!bambuddy.IsInitialized) await bambuddy.Init();

                var created = await bambuddy.CreateSpoolsFromBarcodeAsync(barcodeEntry, barcodePrice, barcodeLocation, barcodeNote, barcodeQuantity);
                if (created.Count > 0)
                {
                    if (!string.IsNullOrWhiteSpace(barcodeInput))
                        CatalogService.SaveLearnedBarcode(barcodeInput, barcodeEntry);

                    lastCreatedSpoolId = created[0].Id;
                    barcodeSuccess = L.T("barcode.added_ok", created.Count);
                    Toasts.Show(barcodeSuccess, ToastKind.Success);
                }
                else
                {
                    barcodeError = L.T("msg.bambuddy_not_connected");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error creating spool from barcode");
                barcodeError = ex.Message;
            }
            finally
            {
                addingBarcode = false;
            }
        }

        public override void Dispose()
        {
            Scanner.SpoolEditFocusRequested -= OnSpoolEditFocusRequested;
            base.Dispose();
        }
    }
}
