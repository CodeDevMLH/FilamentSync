using Bambuddy.Api.Api;
using Bambuddy.Api.Client;
using Bambuddy.Api.Extensions;
using Bambuddy.Api.Model;
using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Matcher;
using BambuMan.Shared.Models;
using BambuMan.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Net.Http.Headers;
using ExternalFilament = SpoolMan.Api.Model.ExternalFilament;
using LogLevel = BambuMan.Shared.Enums.LogLevel;

namespace BambuMan.Shared.Managers
{
    /// <summary>
    /// Inventory backend for a Bambuddy server. Mirrors <see cref="SpoolmanManager"/>'s narrow surface but talks
    /// to the Bambuddy inventory API. Phase 1 matches a scanned tag against a client-side spool cache (no by-tag
    /// endpoint upstream yet). Auth is the API key sent as <c>Authorization: Bearer bb_xxx</c>, which Bambuddy
    /// accepts as an API key.
    /// </summary>
    public class BambuddyManager(ILogger<BambuddyManager>? logger) : BaseManager(logger)
    {
        public string? ApiKey { get; set; }

        /// <summary>Which RFID identifier is linked to newly created Bambuddy spools (defaults to 32-char AMS-compatible tray UUID).</summary>
        public BambuddyTagIdMode TagIdMode { get; set; } = BambuddyTagIdMode.TrayUuid;

        /// <summary>When true (default), resolves Bambu Lab color names and effects from Bambuddy's own color catalog for 1:1 AMS parity.</summary>
        public bool UseBambuddyColorCatalog { get; set; } = true;

        /// <summary>Default empty spool core weight in grams used for new spools (default 250 g).</summary>
        public int DefaultEmptyWeight { get; set; } = CoreWeight;

        /// <summary>
        /// When true (default), the scanned spool weight field shows &amp; expects gross weight (filament + empty spool, e.g. 1250 g).
        /// When false, it shows &amp; expects net filament weight only (e.g. 1000 g).
        /// </summary>
        public bool IncludeEmptyWeightInScan { get; set; } = true;

        /// <summary>Filament database used for NFC catalog enrichment (defaults to embedded SpoolmanDB).</summary>
        public FilamentCatalogSource CatalogSource { get; set; } = FilamentCatalogSource.SpoolmanDb;

        /// <summary>Optional multi-database catalog service for OFD / SpoolmanDB-Community / barcode lookups.</summary>
        public FilamentCatalogService? CatalogService { get; set; }

        /// <summary>Canonical brand name Bambuddy uses for Bambu Lab filaments (matches AMS auto-import and OFD).</summary>
        public const string BambuLabBrand = "Bambu Lab";

        /// <summary>Bambuddy's <c>ALLOWED_EFFECT_TYPES</c>.</summary>
        private static readonly HashSet<string> BambuddyEffectTypes =
        [
            "sparkle", "wood", "marble", "glow", "matte", "silk", "galaxy", "rainbow", "metal", "translucent",
            "gradient", "dual-color", "tri-color", "multicolor"
        ];

        private readonly Lock spoolLock = new();
        private List<SpoolResponse> cachedSpools = [];
        private List<ExternalFilament> bambuLabFilaments = [];
        private List<ColorEntryResponse> bambuddyColors = [];
        private bool colorCatalogLoaded;

        // The spool + scan info most recently surfaced via OnSpoolFound, retained for UpdateCurrentSpoolAsync.
        private SpoolResponse? currentSpool;
        private BambuFilamentInfo? currentInfo;

        private bool catalogLoaded;
        private bool spoolsLoaded;
        private bool byTagSupported; // server exposes GET /inventory/spools/by-tag -> per-scan lookup, no cache preload

        /// <summary>
        /// All spools cached locally, scanned by tray_uuid (thread-safe; refreshed on init, appended on create).
        /// </summary>
        public List<SpoolResponse> CachedSpools
        {
            get { lock (spoolLock) return cachedSpools; }
            set { lock (spoolLock) cachedSpools = value; }
        }

        /// <summary>Color catalog entries fetched from Bambuddy's <c>/api/v1/inventory/colors</c> endpoint.</summary>
        public List<ColorEntryResponse> BambuddyColorCatalog
        {
            get { lock (spoolLock) return bambuddyColors; }
            set { lock (spoolLock) bambuddyColors = value; }
        }

        /// <summary>Reload the NFC filament catalog on the next init (e.g. after switching <see cref="CatalogSource"/>).</summary>
        public void InvalidateCatalog() => catalogLoaded = false;

        /// <summary>Reload Bambuddy's color catalog on the next init (e.g. after toggling <see cref="UseBambuddyColorCatalog"/>).</summary>
        public void InvalidateColorCatalog() => colorCatalogLoaded = false;

        #region BaseManager overrides

        public override InventoryBackend Backend => InventoryBackend.Bambuddy;

        public override SpoolEditFields EditFields => new(BuyDate: false, LotNr: false);

        protected override IHost CreateApiHost(string normalizedApiUrl)
        {
            return Host.CreateDefaultBuilder([]).ConfigureServices((_, services) =>
                {
                    services.AddApi(options =>
                    {
                        options.AddApiHttpClients(client =>
                        {
                            client.BaseAddress = new Uri(normalizedApiUrl);
                            client.Timeout = TimeSpan.FromSeconds(10);
                            if (!string.IsNullOrWhiteSpace(ApiKey))
                                client.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", ApiKey.Trim());
                        }, builder =>
                        {
                            builder.AddRetryPolicy(3);
                        });

                        // The generated client always pulls a BearerToken from the provider. Bambuddy accepts an
                        // API key sent as "Authorization: Bearer bb_xxx", so register the key as the bearer token.
                        options.AddTokens(new BearerToken(ApiKey?.Trim() ?? string.Empty));
                    });
                })
            .Build();
        }

        protected override async Task<bool> CheckHealthAsync()
        {
            if (ApiHost == null) return IsHealth = false;

            var defaultApi = ApiHost.Services.GetRequiredService<IDefaultApi>();
            var health = await defaultApi.HealthCheckHealthGetAsync();

            if (health.TryOk(out _)) return IsHealth = true;

            await Log(LogLevel.Warning, $"Can't connect to api. Api response: {health.RawContent.Truncated()}");
            return IsHealth = false;
        }

        protected override async Task<bool> LoadInitialDataAsync()
        {
            if (!catalogLoaded)
            {
                bambuLabFilaments = CatalogService != null
                    ? await CatalogService.GetBambuFilamentsAsync(CatalogSource)
                    : ExternalFilamentMatcher.LoadEmbeddedFilaments();
                catalogLoaded = true;
                await Log(LogLevel.Information, $"Loaded filaments ({CatalogSource.DisplayName()}): {bambuLabFilaments.Count}");
            }

            if (UseBambuddyColorCatalog && !colorCatalogLoaded && ApiHost != null)
            {
                try
                {
                    var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                    var colorsResult = await inventoryApi.GetColorCatalogApiV1InventoryColorsGetAsync();
                    if (colorsResult.TryOk(out var colors) && colors != null)
                    {
                        BambuddyColorCatalog = colors;
                        colorCatalogLoaded = true;
                        await Log(LogLevel.Information, $"Loaded Bambuddy color catalog: {colors.Count} entries");
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    await Log(LogLevel.Warning, $"Bambuddy color catalog fetch skipped: {ex.Message}");
                }
            }

            if (!spoolsLoaded)
            {
                try
                {
                    if (ApiHost != null)
                    {
                        var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                        byTagSupported = await ProbeByTagSupportAsync(inventoryApi);

                        // With by-tag we look up per scan, so the full-list preload is only needed as the
                        // fallback for older servers that don't expose the endpoint.
                        if (!byTagSupported) await LoadSpools();
                    }

                    spoolsLoaded = true;
                    await Log(LogLevel.Information, byTagSupported
                        ? "by-tag endpoint available; skipped spool cache preload"
                        : $"by-tag endpoint unavailable; cached {CachedSpools.Count} spools for fallback");
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    await Log(LogLevel.Warning, $"Spool init failed: {ex.Message}");
                }
            }

            return catalogLoaded && spoolsLoaded;
        }

        protected override void ResetInitState()
        {
            catalogLoaded = false;
            colorCatalogLoaded = false;
            spoolsLoaded = false;
            byTagSupported = false;
        }

        public override async Task RefreshLocationsAsync()
        {
            if (ApiHost == null && string.IsNullOrWhiteSpace(ApiUrl)) return;

            var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) Official Bambuddy storage-location catalog (GET /api/v1/inventory/locations)
            if (!string.IsNullOrWhiteSpace(ApiUrl))
            {
                try
                {
                    var baseUrl = ApiUrl.Trim().TrimEnd('/');
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    if (!string.IsNullOrWhiteSpace(ApiKey))
                    {
                        var key = ApiKey.Trim();
                        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                        http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", key);
                    }

                    using var resp = await http.GetAsync($"{baseUrl}/api/v1/inventory/locations");
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync();
                        var token = JToken.Parse(body);
                        var array = token as JArray ?? token["locations"] as JArray ?? token["items"] as JArray;
                        if (array != null)
                        {
                            foreach (var item in array.OfType<JObject>())
                            {
                                var name = item["name"]?.Value<string>()?.Trim();
                                if (!string.IsNullOrEmpty(name)) locations.Add(name);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    await Log(LogLevel.Debug, $"Bambuddy location catalog fetch skipped: {ex.Message}");
                }
            }

            // 2) Merge any storage_location strings already present on active spools (backwards-compatible with older Bambuddy)
            if (ApiHost != null)
            {
                try
                {
                    var spools = await ListActiveSpoolsAsync();
                    foreach (var loc in spools.Select(s => s.StorageLocation?.Trim()).Where(l => !string.IsNullOrEmpty(l)))
                        locations.Add(loc!);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    await Log(LogLevel.Warning, $"Failed to refresh Bambuddy locations: {ex.Message}");
                }
            }

            ExistingLocations = locations
                .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await Log(LogLevel.Information, $"Loaded Bambuddy locations: {ExistingLocations.Length}");
            RaiseLocationsLoaded();
        }

        #endregion

        private async Task LoadSpools()
        {
            if (ApiHost == null) return;

            var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();

            // Include archived spools: scanning an archived tag must match its existing spool instead of creating a
            // duplicate. Mirrors the by-tag lookup, which also includes archived by default.
            var result = await inventoryApi.ListSpoolsApiV1InventorySpoolsGetAsync(includeArchived: new Option<bool>(true));

            if (result.TryOk(out var spools) && spools != null)
            {
                CachedSpools = spools;
                await Log(LogLevel.Information, $"Loaded spools: {spools.Count}");
            }
            else
            {
                await Log(LogLevel.Warning, $"Error loading spools. Api response: {result.RawContent.Truncated()}");
            }
        }

        public override async Task<bool> InventorySpool(BambuFilamentInfo info, DateTime? buyDate, decimal? price, string? lotNr, string? location)
        {
            if (ApiHost == null) return false;

            try
            {
                var (ok, matched) = await ResolveFilament(info);
                if (!ok) return false;

                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();

                var existing = await FindSpoolByTagAsync(info.TrayUid, info.SerialNumber);
                var tagLabel = (TagIdMode == BambuddyTagIdMode.TagUid ? info.SerialNumber : info.TrayUid) ?? info.TrayUid ?? info.SerialNumber;

                if (existing == null)
                {
                    var catalogColor = UseBambuddyColorCatalog
                        ? ResolveBambuddyColor(BambuddyColorCatalog, info.Color, info.DetailedFilamentType)
                        : null;

                    var createResult = await inventoryApi.CreateSpoolApiV1InventorySpoolsPostAsync(BuildSpoolCreate(info, matched, price, location, catalogColor, DefaultEmptyWeight));

                    if (!createResult.TryOk(out var created) || created == null)
                    {
                        await LogAndSetStatus(ManagerStatusType.Error, LogLevel.Error, $"Can't add spool. Api response: {createResult.RawContent.Truncated()}");
                        return false;
                    }

                    var linkResult = await inventoryApi.LinkTagToSpoolApiV1InventorySpoolsSpoolIdLinkTagPatchAsync(created.Id, BuildLinkTagRequest(info, TagIdMode));

                    SpoolResponse spool;
                    if (linkResult.TryOk(out var linked) && linked != null)
                    {
                        spool = linked;
                    }
                    else
                    {
                        spool = created;
                        await Log(LogLevel.Warning, $"Spool #{created.Id} created, but linking tag '{tagLabel}' failed (HTTP {(int)linkResult.StatusCode}): {linkResult.RawContent.Truncated()}");
                    }

                    AddToCache(spool);
                    var addedMsg = L.T("msg.spool_added", tagLabel?.TrimTo(14, "..."));
                    ShowMessage(false, addedMsg);
                    await Log(LogLevel.Success, addedMsg);
                    OnSpoolInventoried(spool, info);
                }
                else
                {
                    // Existing spool: never touch weight/price on scan.
                    // When OverrideLocationOnRead is enabled and a default location is configured,
                    // update ONLY storage_location immediately, and still show the orange notice banner.
                    var trimmedLocation = location?.Trim();
                    var movedToLocation = false;

                    if (OverrideLocationOnRead && !string.IsNullOrEmpty(trimmedLocation) &&
                        !string.Equals(existing.StorageLocation?.Trim(), trimmedLocation, StringComparison.OrdinalIgnoreCase))
                    {
                        var updateResult = await inventoryApi.UpdateSpoolApiV1InventorySpoolsSpoolIdPatchAsync(
                            existing.Id,
                            new SpoolUpdate(storageLocation: new Option<string?>(trimmedLocation)));

                        if (updateResult.TryOk(out var updated) && updated != null)
                        {
                            existing = updated;
                            AddToCache(updated);
                            movedToLocation = true;
                            await Log(LogLevel.Success, L.T("msg.location_updated", trimmedLocation, tagLabel?.TrimTo(14, "...")));
                        }
                        else
                        {
                            await Log(LogLevel.Warning, $"Failed to update location to '{trimmedLocation}'. Api response: {updateResult.RawContent.Truncated()}");
                        }
                    }

                    var existsMsg = movedToLocation
                        ? L.T("msg.spool_already_exists_moved", tagLabel?.TrimTo(14, "..."), trimmedLocation)
                        : L.T("msg.spool_already_exists", tagLabel?.TrimTo(14, "..."));
                    ShowWarning(existsMsg);
                    await Log(LogLevel.Warning, existsMsg);
                    OnSpoolInventoried(existing, info);
                }

                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                await HandleNetworkError(ex, "Inventory spool");
                return false;
            }
        }

        public override async Task UpdateCurrentSpoolAsync(SpoolEditInput input)
        {
            if (ApiHost == null || currentSpool == null) return;

            try
            {
                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();

                // current weight -> weight_used (gross weight includes empty spool when IncludeEmptyWeightInScan is true).
                // Bambuddy has no Buy date / Lot nr, so those fields of the input are ignored.
                decimal? weightUsed = null;
                if (input.Weight.HasValue)
                {
                    decimal empty = IncludeEmptyWeightInScan ? (input.EmptyWeight ?? currentSpool.CoreWeight ?? DefaultEmptyWeight) : 0;
                    var label = currentSpool.LabelWeight ?? 0;
                    weightUsed = Math.Max(empty + label - input.Weight.Value, 0);
                }

                var labelWeight = currentSpool.LabelWeight ?? 1000;
                decimal? costPerKg = input.Price.HasValue ? input.Price.Value / (labelWeight / 1000m) : null;

                // Re-apply the Bambu taxonomy + slicer preset from the scan so editing also fixes spools created
                // before this mapping existed (our edit panel doesn't expose these fields). Unset Options when we
                // have no scan info, so the PATCH leaves the stored values untouched.
                Option<string?> material = default, subtype = default, colorName = default, effectType = default, brand = default, slicerFilament = default, slicerFilamentName = default;
                if (currentInfo != null)
                {
                    var derived = DeriveFilament(currentInfo);
                    material = new Option<string?>(derived.material);
                    subtype = new Option<string?>(derived.subtype); // null clears subtype (correct for ASA)
                    brand = new Option<string?>(NormalizeBrand(currentSpool.Brand));
                    var normalizedColor = NormalizeColorName(currentSpool.ColorName, derived.subtype);
                    if (!string.Equals(normalizedColor, currentSpool.ColorName, StringComparison.Ordinal))
                        colorName = new Option<string?>(normalizedColor);
                    var derivedEffect = DeriveEffectType(derived.subtype);
                    if (derivedEffect != null && string.IsNullOrEmpty(currentSpool.EffectType))
                        effectType = new Option<string?>(derivedEffect);
                    if (derived.slicerFilament != null)
                    {
                        slicerFilament = new Option<string?>(derived.slicerFilament);
                        slicerFilamentName = new Option<string?>(derived.slicerFilamentName);
                    }
                }

                var normalizedLocation = string.IsNullOrWhiteSpace(input.Location) ? null : input.Location.Trim();
                var update = new SpoolUpdate(
                    material: material,
                    subtype: subtype,
                    colorName: colorName,
                    effectType: effectType,
                    brand: brand,
                    weightUsed: weightUsed.HasValue ? new Option<decimal?>(weightUsed) : default,
                    coreWeight: input.EmptyWeight.HasValue ? new Option<int?>((int)input.EmptyWeight.Value) : default,
                    slicerFilament: slicerFilament,
                    slicerFilamentName: slicerFilamentName,
                    costPerKg: costPerKg.HasValue ? new Option<decimal?>(costPerKg) : default,
                    storageLocation: new Option<string?>(normalizedLocation));

                var result = await inventoryApi.UpdateSpoolApiV1InventorySpoolsSpoolIdPatchAsync(currentSpool.Id, update);

                if (result.TryOk(out var updated) && updated != null)
                {
                    currentSpool = updated;
                    AddToCache(updated);
                    ShowMessage(false, L.T("msg.spool_updated_weight", $"{weightUsed:0.#}"));
                    await Log(LogLevel.Success, $"Spool {updated.Id} updated");
                }
                else
                {
                    await LogAndSetStatus(ManagerStatusType.Error, LogLevel.Error, $"Can't update spool. Api response: {result.RawContent.Truncated()}");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                await HandleNetworkError(ex, "Update spool");
            }
        }

        /// <summary>Archive (soft-delete) a spool by id. Used for test cleanup; may be surfaced in the UI later.</summary>
        public async Task ArchiveSpoolAsync(int id)
        {
            if (ApiHost == null) return;

            var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
            await inventoryApi.ArchiveSpoolApiV1InventorySpoolsSpoolIdArchivePostAsync(id);
        }

        /// <summary>Archive a Bambuddy spool (soft-delete / hide from active inventory) with error reporting.</summary>
        public async Task<(bool ok, string? error)> ArchiveSpoolDetailedAsync(int id)
        {
            if (ApiHost == null) return (false, L.T("msg.bambuddy_not_connected"));

            try
            {
                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                var result = await inventoryApi.ArchiveSpoolApiV1InventorySpoolsSpoolIdArchivePostAsync(id);

                if (result.IsOk || (int)result.StatusCode is >= 200 and < 300)
                {
                    if (result.TryOk(out var archived) && archived != null) AddToCache(archived);
                    await Log(LogLevel.Success, $"Archived spool #{id}");
                    return (true, null);
                }

                return (false, result.RawContent.Truncated());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>Permanently delete a Bambuddy spool by id.</summary>
        public async Task<(bool ok, string? error)> DeleteSpoolAsync(int id)
        {
            if (ApiHost == null) return (false, L.T("msg.bambuddy_not_connected"));

            try
            {
                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                var result = await inventoryApi.DeleteSpoolApiV1InventorySpoolsSpoolIdDeleteAsync(id);

                if (result.IsOk || (int)result.StatusCode is >= 200 and < 300)
                {
                    lock (spoolLock) cachedSpools.RemoveAll(x => x.Id == id);
                    await Log(LogLevel.Success, $"Deleted spool #{id}");
                    return (true, null);
                }

                return (false, result.RawContent.Truncated());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Create one or more spools in Bambuddy from a barcode / manual lookup (for third-party or sealed-box spools).
        /// Returns the created spools (empty if creation failed).
        /// </summary>
        public async Task<List<SpoolResponse>> CreateSpoolsFromBarcodeAsync(
            BarcodeFilamentMatch match,
            decimal? price = null,
            string? location = null,
            string? note = null,
            int quantity = 1)
        {
            var created = new List<SpoolResponse>();
            if (ApiHost == null) return created;

            quantity = Math.Clamp(quantity, 1, 50);
            var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
            var payload = BuildSpoolCreateFromBarcode(match, price, location, note, DefaultEmptyWeight);

            for (var i = 0; i < quantity; i++)
            {
                var result = await inventoryApi.CreateSpoolApiV1InventorySpoolsPostAsync(payload);
                if (!result.TryOk(out var spool) || spool == null)
                {
                    await LogAndSetStatus(ManagerStatusType.Error, LogLevel.Error, $"Can't add spool. Api response: {result.RawContent.Truncated()}");
                    break;
                }

                AddToCache(spool);
                created.Add(spool);
            }

            if (created.Count > 0)
            {
                var label = $"{match.Brand} {match.Material} {match.ColorName}".Trim();
                await Log(LogLevel.Success, $"Added {created.Count} spool(s): {label}");
                ShowMessage(false, $"Added {created.Count}× {label}");
            }

            return created;
        }

        /// <summary>Build a Bambuddy <see cref="SpoolCreate"/> body from a barcode or manual third-party filament entry.</summary>
        public static SpoolCreate BuildSpoolCreateFromBarcode(
            BarcodeFilamentMatch match,
            decimal? price = null,
            string? location = null,
            string? note = null,
            int defaultCoreWeight = CoreWeight)
        {
            var labelWeight = match.LabelWeight > 0 ? match.LabelWeight : 1000;
            var costPerKg = CostPerKg(price, labelWeight);
            var material = FilamentCatalogService.CanonicalMaterial(match.Material);
            var subtype = string.IsNullOrWhiteSpace(match.Subtype) ? null : match.Subtype.Trim();
            var colorName = NormalizeColorName(match.ColorName, subtype);
            var rgba = FilamentCatalogService.NormalizeRgba(match.Rgba);
            var brand = string.IsNullOrWhiteSpace(match.Brand) ? null : NormalizeBrand(match.Brand);
            var effectType = match.EffectType ?? DeriveEffectType(subtype);

            return new SpoolCreate(
                material: material,
                subtype: new Option<string?>(subtype),
                colorName: new Option<string?>(colorName),
                rgba: rgba == null ? default : new Option<string?>(rgba),
                extraColors: string.IsNullOrWhiteSpace(match.ExtraColors) ? default : new Option<string?>(match.ExtraColors),
                effectType: effectType == null ? default : new Option<string?>(effectType),
                brand: brand == null ? default : new Option<string?>(brand),
                labelWeight: new Option<int?>(labelWeight),
                coreWeight: new Option<int?>(match.CoreWeight ?? defaultCoreWeight),
                nozzleTempMin: match.NozzleTempMin.HasValue ? new Option<int?>(match.NozzleTempMin) : default,
                nozzleTempMax: match.NozzleTempMax.HasValue ? new Option<int?>(match.NozzleTempMax) : default,
                note: string.IsNullOrWhiteSpace(note) ? default : new Option<string?>(note.Trim()),
                dataOrigin: new Option<string?>("barcode_scan"),
                costPerKg: costPerKg.HasValue ? new Option<decimal?>(costPerKg) : default,
                storageLocation: string.IsNullOrWhiteSpace(location) ? default : new Option<string?>(location.Trim()));
        }

        /// <summary>Link a custom (e.g. NTAG215/OpenSpool) tag hardware UID to an existing Bambuddy spool.</summary>
        public async Task<(bool ok, SpoolResponse? spool, string? error)> LinkCustomTagAsync(int spoolId, string tagUid, string tagType = "openspool")
        {
            if (ApiHost == null) return (false, null, "Bambuddy is not connected.");

            var normalizedUid = NormalizeHexId(tagUid);
            if (string.IsNullOrEmpty(normalizedUid)) return (false, null, "Tag UID is empty.");

            try
            {
                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                var result = await inventoryApi.LinkTagToSpoolApiV1InventorySpoolsSpoolIdLinkTagPatchAsync(spoolId,
                    new LinkTagRequest(
                        tagUid: new Option<string?>(normalizedUid),
                        tagType: new Option<string?>(tagType),
                        dataOrigin: new Option<string?>("nfc_link")));

                if (result.TryOk(out var linked) && linked != null)
                {
                    AddToCache(linked);
                    await Log(LogLevel.Success, $"Linked custom NFC tag '{normalizedUid}' to spool #{spoolId}");
                    return (true, linked, null);
                }

                return (false, null, result.RawContent.Truncated());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (false, null, ex.Message);
            }
        }

        /// <summary>List all active (non-archived) spools from Bambuddy (for tag linking and AMS assignment).</summary>
        public async Task<List<SpoolResponse>> ListActiveSpoolsAsync()
        {
            var (spools, _) = await ListActiveSpoolsDetailedAsync();
            return spools;
        }

        /// <summary>List all active (non-archived) spools from Bambuddy with explicit API error reporting.</summary>
        public async Task<(List<SpoolResponse> Spools, string? Error)> ListActiveSpoolsDetailedAsync()
        {
            if (ApiHost == null) return ([], L.T("msg.bambuddy_not_connected"));

            try
            {
                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                var result = await inventoryApi.ListSpoolsApiV1InventorySpoolsGetAsync(includeArchived: new Option<bool>(false));

                if (result.TryOk(out var spools) && spools != null)
                {
                    CachedSpools = spools;
                    return (spools, null);
                }

                var err = $"HTTP {(int)result.StatusCode}: {result.RawContent.Truncated()}";
                await Log(LogLevel.Warning, $"Failed to list active spools: {err}");
                return ([], err);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                await Log(LogLevel.Warning, $"Failed to list active spools: {ex.Message}");
                return ([], ex.Message);
            }
        }

        public record PrinterItem(int Id, string Name);

        public record AmsSlotInfo(
            int AmsId,
            int TrayId,
            int? SpoolId,
            string Label,
            string? ColorHex,
            int? RemainPercent,
            bool IsAssigned);

        /// <summary>
        /// Fetch currently loaded spools for a printer's AMS slots (and external spool at 255/254)
        /// by combining live MQTT printer status (<c>/api/v1/printers/{id}/status</c>) with Bambuddy
        /// inventory assignments (<c>/api/v1/inventory/assignments?printer_id={id}</c>).
        /// </summary>
        public async Task<Dictionary<(int AmsId, int TrayId), AmsSlotInfo>> GetPrinterAmsSlotsAsync(int printerId)
        {
            var result = new Dictionary<(int AmsId, int TrayId), AmsSlotInfo>();
            if (string.IsNullOrWhiteSpace(ApiUrl) || printerId <= 0) return result;

            try
            {
                var baseUrl = ApiUrl.Trim().TrimEnd('/');
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                if (!string.IsNullOrWhiteSpace(ApiKey))
                {
                    var key = ApiKey.Trim();
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", key);
                }

                // 1) Live MQTT printer status (AMS units + trays + external vt_tray)
                try
                {
                    using var statusResp = await http.GetAsync($"{baseUrl}/api/v1/printers/{printerId}/status");
                    if (statusResp.IsSuccessStatusCode)
                    {
                        var statusJson = await statusResp.Content.ReadAsStringAsync();
                        var root = JObject.Parse(statusJson);

                        if (root["ams"] is JArray amsUnits)
                        {
                            foreach (var unit in amsUnits.OfType<JObject>())
                            {
                                var amsId = unit["id"]?.Value<int?>();
                                if (!amsId.HasValue || unit["tray"] is not JArray trays) continue;

                                foreach (var tray in trays.OfType<JObject>())
                                {
                                    var trayId = tray["id"]?.Value<int?>();
                                    if (!trayId.HasValue) continue;
                                    var parsed = ParseLiveTray(amsId.Value, trayId.Value, tray);
                                    if (parsed != null) result[(amsId.Value, trayId.Value)] = parsed;
                                }
                            }
                        }

                        if (root["vt_tray"] is JObject vtTray)
                        {
                            var ext = ParseLiveTray(255, 254, vtTray);
                            if (ext != null) result[(255, 254)] = ext;
                        }
                    }
                }
                catch (Exception ex)
                {
                    await Log(LogLevel.Debug, $"Printer #{printerId} live status fetch skipped: {ex.Message}");
                }

                // 2) Bambuddy inventory assignments (enrich or populate slots with exact Bambuddy spool metadata)
                try
                {
                    using var assignResp = await http.GetAsync($"{baseUrl}/api/v1/inventory/assignments?printer_id={printerId}");
                    if (assignResp.IsSuccessStatusCode)
                    {
                        var assignJson = await assignResp.Content.ReadAsStringAsync();
                        var token = JToken.Parse(assignJson);
                        var array = token as JArray ?? token["assignments"] as JArray ?? token["items"] as JArray;
                        if (array != null)
                        {
                            foreach (var item in array.OfType<JObject>())
                            {
                                var amsId = item["ams_id"]?.Value<int?>();
                                var trayId = item["tray_id"]?.Value<int?>();
                                if (!amsId.HasValue || !trayId.HasValue) continue;

                                var spoolId = item["spool_id"]?.Value<int?>();
                                var spoolObj = item["spool"] as JObject;
                                var label = BuildAssignmentLabel(spoolObj, item, spoolId);
                                var color = NormalizeHex6(spoolObj?["rgba"]?.Value<string>() ?? item["fingerprint_color"]?.Value<string>());

                                result.TryGetValue((amsId.Value, trayId.Value), out var live);
                                result[(amsId.Value, trayId.Value)] = new AmsSlotInfo(
                                    AmsId: amsId.Value,
                                    TrayId: trayId.Value,
                                    SpoolId: spoolId,
                                    Label: label,
                                    ColorHex: color ?? live?.ColorHex,
                                    RemainPercent: live?.RemainPercent,
                                    IsAssigned: true);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    await Log(LogLevel.Debug, $"Printer #{printerId} assignments fetch skipped: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                await Log(LogLevel.Warning, $"Failed to load AMS slots for printer #{printerId}: {ex.Message}");
            }

            return result;
        }

        private static AmsSlotInfo? ParseLiveTray(int amsId, int trayId, JObject tray)
        {
            var subBrands = tray["tray_sub_brands"]?.Value<string>()?.Trim();
            var trayType = tray["tray_type"]?.Value<string>()?.Trim();
            var colorHex = NormalizeHex6(tray["tray_color"]?.Value<string>());
            var remainRaw = tray["remain"]?.Value<int?>();
            int? remain = remainRaw is >= 0 and <= 100 ? remainRaw : null;

            // Empty trays have no tray_type and no sub_brands.
            if (string.IsNullOrEmpty(trayType) && string.IsNullOrEmpty(subBrands)) return null;

            var label = !string.IsNullOrEmpty(subBrands) ? subBrands : trayType!;
            return new AmsSlotInfo(amsId, trayId, SpoolId: null, Label: label, ColorHex: colorHex, RemainPercent: remain, IsAssigned: false);
        }

        private static string BuildAssignmentLabel(JObject? spoolObj, JObject item, int? spoolId)
        {
            if (spoolObj != null)
            {
                var parts = new[]
                {
                    spoolObj["brand"]?.Value<string>(),
                    spoolObj["material"]?.Value<string>(),
                    spoolObj["subtype"]?.Value<string>(),
                    spoolObj["color_name"]?.Value<string>()
                }.Where(x => !string.IsNullOrWhiteSpace(x));
                var joined = string.Join(" ", parts);
                if (!string.IsNullOrWhiteSpace(joined)) return joined;
            }

            var fpType = item["fingerprint_type"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(fpType)) return fpType;
            return spoolId.HasValue ? $"Spool #{spoolId.Value}" : "Spool";
        }

        private static string? NormalizeHex6(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var clean = raw.Trim().TrimStart('#').ToUpperInvariant();
            if (clean.Length >= 6 && clean[..6].All(Uri.IsHexDigit)) return clean[..6];
            return null;
        }

        /// <summary>List all printers configured in Bambuddy.</summary>
        public async Task<List<PrinterResponse>> ListPrintersAsync()
        {
            if (ApiHost == null) return [];

            var printersApi = ApiHost.Services.GetRequiredService<IPrintersApi>();
            var result = await printersApi.ListPrintersApiV1PrintersGetAsync();
            return result.TryOk(out var printers) && printers != null ? printers : [];
        }

        /// <summary>
        /// Resilient printer list fetch for the AMS UI: parses JSON directly so newer Bambuddy API fields
        /// never fail OpenAPI deserialization, and returns a clear error message on HTTP 401/403 permission failures.
        /// </summary>
        public async Task<(List<PrinterItem> Printers, string? Error)> ListPrintersDetailedAsync()
        {
            if (string.IsNullOrWhiteSpace(ApiUrl))
                return ([], L.T("msg.bambuddy_not_connected"));

            try
            {
                var baseUrl = ApiUrl.Trim().TrimEnd('/');
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                if (!string.IsNullOrWhiteSpace(ApiKey))
                {
                    var key = ApiKey.Trim();
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", key);
                }

                // Trailing slash matches FastAPI route /api/v1/printers/ (avoids 307 redirect stripping Authorization).
                using var response = await http.GetAsync($"{baseUrl}/api/v1/printers/");
                var body = await response.Content.ReadAsStringAsync();

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return ([], L.T("ams.printers_forbidden"));

                if (!response.IsSuccessStatusCode)
                    return ([], $"HTTP {(int)response.StatusCode}: {body.Truncated()}");

                var token = JToken.Parse(body);
                var array = token as JArray ?? token["printers"] as JArray ?? token["items"] as JArray;
                if (array == null) return ([], null);

                var list = new List<PrinterItem>();
                foreach (var item in array.OfType<JObject>())
                {
                    var id = item["id"]?.Value<int?>();
                    var name = item["name"]?.Value<string>();
                    if (id.HasValue && !string.IsNullOrWhiteSpace(name))
                        list.Add(new PrinterItem(id.Value, name.Trim()));
                }

                return (list, null);
            }
            catch (Exception ex)
            {
                await Log(LogLevel.Warning, $"Failed to load Bambuddy printers: {ex.Message}");
                return ([], ex.Message);
            }
        }

        /// <summary>
        /// Assign a Bambuddy inventory spool to a printer's AMS slot (or external spool: amsId=255, trayId=254).
        /// Bambuddy configures the AMS slot via MQTT with the spool's material, color, and temperatures.
        /// </summary>
        public async Task<(bool ok, string? error)> AssignSpoolToAmsSlotAsync(int spoolId, int printerId, int amsId, int trayId)
        {
            if (ApiHost == null) return (false, "Bambuddy is not connected.");

            try
            {
                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                var result = await inventoryApi.AssignSpoolApiV1InventoryAssignmentsPostAsync(
                    new SpoolAssignmentCreate(spoolId, printerId, amsId, trayId));

                if (result.IsOk)
                {
                    await Log(LogLevel.Success, $"Assigned spool #{spoolId} to printer #{printerId} AMS {amsId} slot {trayId}");
                    return (true, null);
                }

                return (false, result.RawContent.Truncated());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>Move only the storage location of the currently scanned spool without modifying weight or price.</summary>
        public async Task<(bool ok, string? error)> QuickMoveCurrentSpoolAsync(string location)
        {
            if (currentSpool == null) return (false, "No spool selected.");
            var trimmed = location?.Trim();
            if (string.IsNullOrEmpty(trimmed)) return (false, "Location is empty.");

            var (ok, updated, error) = await UpdateSpoolByIdAsync(currentSpool.Id, location: trimmed);
            if (ok && updated != null)
            {
                currentSpool = updated;
                await Log(LogLevel.Success, L.T("msg.location_updated", trimmed, $"#{updated.Id}"));
                return (true, null);
            }

            await LogAndSetStatus(ManagerStatusType.Error, LogLevel.Error, $"Can't update location. Api response: {error}");
            return (false, error);
        }

        /// <summary>Update weight, storage location, or note of any Bambuddy spool by id (used by the Inventory view).</summary>
        public async Task<(bool ok, SpoolResponse? spool, string? error)> UpdateSpoolByIdAsync(
            int spoolId,
            decimal? grossWeight = null,
            int? coreWeight = null,
            int? labelWeight = null,
            string? location = null,
            string? note = null)
        {
            if (ApiHost == null) return (false, null, L.T("msg.bambuddy_not_connected"));

            try
            {
                Option<decimal?> weightUsedOpt = default;
                if (grossWeight.HasValue)
                {
                    var empty = coreWeight ?? CoreWeight;
                    var label = labelWeight ?? 1000;
                    var used = Math.Max(empty + label - grossWeight.Value, 0);
                    weightUsedOpt = new Option<decimal?>(used);
                }

                var update = new SpoolUpdate(
                    weightUsed: weightUsedOpt,
                    coreWeight: coreWeight.HasValue ? new Option<int?>(coreWeight) : default,
                    storageLocation: location != null ? new Option<string?>(string.IsNullOrWhiteSpace(location) ? null : location.Trim()) : default,
                    note: note != null ? new Option<string?>(string.IsNullOrWhiteSpace(note) ? null : note.Trim()) : default);

                var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
                var result = await inventoryApi.UpdateSpoolApiV1InventorySpoolsSpoolIdPatchAsync(spoolId, update);

                if (result.TryOk(out var updated) && updated != null)
                {
                    AddToCache(updated);
                    return (true, updated, null);
                }

                return (false, null, result.RawContent.Truncated());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (false, null, ex.Message);
            }
        }

        /// <summary>Look up a custom-tagged (non-Bambu) spool in Bambuddy by its NFC hardware UID.</summary>
        public async Task<SpoolResponse?> FindSpoolByCustomTagAsync(string tagUid)
        {
            var normalized = NormalizeHexId(tagUid);
            if (string.IsNullOrEmpty(normalized)) return null;

            return await FindSpoolByTagAsync(null, normalized);
        }

        /// <summary>Look up any Bambu or custom-tagged spool in Bambuddy by tray UUID and/or hardware UID.</summary>
        public async Task<SpoolResponse?> FindSpoolByAnyTagAsync(string? trayUid, string? tagUid)
        {
            var normTray = NormalizeHexId(trayUid);
            var normUid = NormalizeHexId(tagUid);
            if (string.IsNullOrEmpty(normTray) && string.IsNullOrEmpty(normUid)) return null;

            return await FindSpoolByTagAsync(
                string.IsNullOrEmpty(normTray) ? null : normTray,
                string.IsNullOrEmpty(normUid) ? null : normUid);
        }

        /// <summary>
        /// One-off connection + API-key probe for the settings "Test" button.
        /// First checks <c>/health</c> (reachability), then verifies authentication &amp; inventory read permission
        /// via <c>GET /api/v1/inventory/spools?limit=1</c> so an invalid API key is caught immediately.
        /// </summary>
        public static async Task<(bool ok, string? error)> TestConnectionAsync(string url, string? apiKey)
        {
            try
            {
                var normalized = url.Trim().TrimEnd('/');
                if (!normalized.IsHttpUrl()) return (false, "Invalid URL format");

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    var key = apiKey.Trim();
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    http.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", key);
                }

                using var healthResp = await http.GetAsync($"{normalized}/health");
                if (!healthResp.IsSuccessStatusCode)
                {
                    var healthBody = await healthResp.Content.ReadAsStringAsync();
                    return (false, $"HTTP {(int)healthResp.StatusCode}: {healthBody.Truncated()}");
                }

                // Verify API key / inventory permission (since /health is unauthenticated).
                using var invResp = await http.GetAsync($"{normalized}/api/v1/inventory/spools?limit=1");
                if (invResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    var invBody = await invResp.Content.ReadAsStringAsync();
                    return (false, $"HTTP {(int)invResp.StatusCode}: {invBody.Truncated()}");
                }

                return (true, null);
            }
            catch (TaskCanceledException)
            {
                return (false, "Connection timed out");
            }
            catch (HttpRequestException ex)
            {
                return (false, ex.Message);
            }
            catch (UriFormatException)
            {
                return (false, "Invalid URL format");
            }
        }

        private async Task<(bool ok, ExternalFilament? matched)> ResolveFilament(BambuFilamentInfo info)
        {
            var result = await ExternalFilamentMatcher.FindExternalFilament(bambuLabFilaments, info, Overrides);

            if (result.Count == 1) return (true, result.First());

            var statusLevel = UnknownFilamentEnabled ? ManagerStatusType.Ready : ManagerStatusType.Error;
            var logLevel = UnknownFilamentEnabled ? LogLevel.Warning : LogLevel.Error;
            var message = result.Count == 0 ? "No matching filament found" : "Found more then 1 matching filament";

            await LogAndSetStatus(statusLevel, logLevel, message, new Exception(info.ToDiagnosticJson()));
            PlayErrorTone();

            // When unknown filaments are enabled, proceed with raw tag data (no catalog enrichment).
            return (UnknownFilamentEnabled, null);
        }

        /// <summary>
        /// Resolve a spool for a scanned tag. When the server exposes the by-tag endpoint (detected at init), looks
        /// it up directly via <see cref="GetSpoolByTagAsync"/> (which also matches archived spools); otherwise scans
        /// the in-memory cache preloaded for older Bambuddy servers. A transient by-tag network error propagates to
        /// the caller's handler rather than being treated as "not found" (which would risk creating a duplicate).
        /// </summary>
        private async Task<SpoolResponse?> FindSpoolByTagAsync(string? trayUid, string? tagUid)
            => byTagSupported ? await GetSpoolByTagAsync(trayUid, tagUid) : FindSpoolByTag(trayUid, tagUid);

        /// <summary>
        /// Direct server lookup of a spool by tag via <c>GET /inventory/spools/by-tag</c> (archived included by
        /// default). Returns null when no spool matches the tag; throws on a transient network error so the caller
        /// can abort instead of mistaking it for "not found".
        /// </summary>
        public async Task<SpoolResponse?> GetSpoolByTagAsync(string? trayUid, string? tagUid, bool includeArchived = true)
        {
            var normalizedTrayUid = NormalizeHexId(trayUid);
            var normalizedTagUid = NormalizeHexId(tagUid);

            if (ApiHost == null || (normalizedTrayUid == null && normalizedTagUid == null)) return null;

            var inventoryApi = ApiHost.Services.GetRequiredService<IInventoryApi>();
            var result = await inventoryApi.GetSpoolByTagApiV1InventorySpoolsByTagGetAsync(
                trayUuid: normalizedTrayUid == null ? default : new Option<string?>(normalizedTrayUid),
                tagUid: normalizedTagUid == null ? default : new Option<string?>(normalizedTagUid),
                includeArchived: new Option<bool>(includeArchived));

            if (result.TryOk(out var found)) return found;
            if ((int)result.StatusCode == 404) return null;

            // Non-404 errors (e.g. 401/403/500) must NOT be treated as "spool not found",
            // otherwise InventorySpool would risk creating a duplicate.
            var err = $"by-tag lookup failed (HTTP {(int)result.StatusCode}): {result.RawContent.Truncated()}";
            await Log(LogLevel.Warning, err);
            throw new HttpRequestException(err, null, result.StatusCode);
        }

        /// <summary>
        /// One-shot init probe for the by-tag endpoint. A server that has it answers a miss with the endpoint's own
        /// 404 (which names the spool); an older server without the route returns FastAPI's bare
        /// <c>{"detail":"Not Found"}</c>. Fails safe: anything ambiguous (other status, non-JSON, network error)
        /// returns false, so the caller preloads the cache and behaves exactly as before.
        /// </summary>
        private static async Task<bool> ProbeByTagSupportAsync(IInventoryApi inventoryApi)
        {
            try
            {
                var probe = await inventoryApi.GetSpoolByTagApiV1InventorySpoolsByTagGetAsync(
                    trayUuid: new Option<string?>("00000000000000000000000000000000"), // valid 32-hex form, won't match
                    includeArchived: new Option<bool>(false));

                if (probe.TryOk(out _)) return true;

                return (int)probe.StatusCode == 404 && probe.RawContent.Contains("spool", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        }

        /// <summary>Find a cached spool by tray_uuid, falling back to tag_uid.</summary>
        public SpoolResponse? FindSpoolByTag(string? trayUid, string? tagUid)
        {
            var spools = CachedSpools;
            var normalizedTrayUid = NormalizeHexId(trayUid);
            var normalizedTagUid = NormalizeHexId(tagUid);

            if (normalizedTrayUid != null)
            {
                var byTray = spools.FirstOrDefault(x => string.Equals(x.TrayUuid, normalizedTrayUid, StringComparison.OrdinalIgnoreCase));
                if (byTray != null) return byTray;
            }

            if (normalizedTagUid != null)
                return spools.FirstOrDefault(x => string.Equals(x.TagUid, normalizedTagUid, StringComparison.OrdinalIgnoreCase));

            return null;
        }

        /// <summary>
        /// Build the tag-link payload for Bambuddy according to <paramref name="mode"/>.
        /// In <see cref="BambuddyTagIdMode.TrayUuid"/> mode (default), only the 32-char uppercase <c>tray_uuid</c> is sent
        /// (leaving <c>tag_uid</c> unset so Bambuddy matches its own AMS auto-import and displays the tray UUID).
        /// In <see cref="BambuddyTagIdMode.TagUid"/> mode (legacy), the 8-char uppercase MIFARE hardware UID is sent as <c>tag_uid</c>.
        /// </summary>
        public static LinkTagRequest BuildLinkTagRequest(BambuFilamentInfo info, BambuddyTagIdMode mode = BambuddyTagIdMode.TrayUuid)
        {
            var trayUuid = NormalizeHexId(info.TrayUid);
            var tagUid = NormalizeHexId(info.SerialNumber);

            Option<string?> tagUidOption = default;
            Option<string?> trayUuidOption = default;

            if (mode == BambuddyTagIdMode.TagUid)
            {
                if (tagUid != null) tagUidOption = new Option<string?>(tagUid);
                else if (trayUuid != null) trayUuidOption = new Option<string?>(trayUuid);
            }
            else
            {
                if (trayUuid != null) trayUuidOption = new Option<string?>(trayUuid);
                else if (tagUid != null) tagUidOption = new Option<string?>(tagUid);
            }

            return new LinkTagRequest(
                tagUid: tagUidOption,
                trayUuid: trayUuidOption,
                tagType: new Option<string?>("bambu_rfid"),
                dataOrigin: new Option<string?>("nfc_scan"));
        }

        /// <summary>
        /// Normalize the manufacturer/brand for Bambuddy so Bambu Lab variants (e.g. "Bambu", "BambuLab", "Bambu Lab")
        /// consistently map to <see cref="BambuLabBrand"/> ("Bambu Lab"), matching Bambuddy's AMS auto-import and OFD.
        /// </summary>
        public static string NormalizeBrand(string? manufacturer)
        {
            if (string.IsNullOrWhiteSpace(manufacturer)) return BambuLabBrand;

            var trimmed = manufacturer.Trim();
            if (trimmed.EqualsCI("Bambu") || trimmed.EqualsCI("BambuLab") || trimmed.EqualsCI("Bambu Lab"))
                return BambuLabBrand;

            return trimmed;
        }

        /// <summary>
        /// Strip redundant subtype prefix from a color name so Bambuddy spools match AMS auto-import naming
        /// (e.g. "Matte Charcoal" with subtype "Matte" -> "Charcoal", "Silk+ Gold" with subtype "Silk+" -> "Gold").
        /// </summary>
        public static string? NormalizeColorName(string? colorName, string? subtype)
        {
            if (string.IsNullOrWhiteSpace(colorName)) return colorName;

            var trimmed = colorName.Trim();
            if (string.IsNullOrWhiteSpace(subtype)) return trimmed;

            var candidates = new List<string> { subtype.Trim() };
            var withoutPlus = subtype.Trim().TrimEnd('+');
            if (!withoutPlus.EqualsCI(subtype.Trim())) candidates.Add(withoutPlus);
            if (withoutPlus.EqualsCI("Silk")) candidates.Add("Silk+");
            if (withoutPlus.EqualsCI("Tough")) candidates.Add("Tough+");

            foreach (var prefix in candidates)
            {
                if (string.IsNullOrEmpty(prefix)) continue;

                var prefixWithSpace = prefix + " ";
                if (trimmed.StartsWith(prefixWithSpace, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefixWithSpace.Length)
                    return trimmed[prefixWithSpace.Length..].Trim();
            }

            return trimmed;
        }

        /// <summary>Map a Bambu subtype ("Matte", "Silk+", "Dual Color", "Wood") to Bambuddy's <c>effect_type</c>, or null.</summary>
        public static string? DeriveEffectType(string? subtype)
        {
            if (string.IsNullOrWhiteSpace(subtype)) return null;

            var raw = subtype.Trim();
            foreach (var candidate in new[] { raw, raw.TrimEnd('+') })
            {
                var effect = candidate.ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
                if (BambuddyEffectTypes.Contains(effect)) return effect;
            }

            return null;
        }

        /// <summary>Comma-separated 8-char RGBA color stops for multi-color spools, or null for single-color spools.</summary>
        public static string? DeriveExtraColors(BambuFilamentInfo info, ExternalFilament? matched)
        {
            if (matched?.ColorHexes is { Count: > 1 } hexes)
            {
                var stops = hexes.Select(FilamentCatalogService.NormalizeRgba).OfType<string>().ToList();
                if (stops.Count > 1) return string.Join(",", stops);
            }

            if (info.ColorCount > 1 &&
                FilamentCatalogService.NormalizeRgba(info.Color) is { } first &&
                FilamentCatalogService.NormalizeRgba(info.SecondColor) is { } second)
            {
                return $"{first},{second}";
            }

            return null;
        }

        /// <summary>
        /// Resolve a Bambu Lab spool's color from Bambuddy's own color catalog, mirroring
        /// Bambuddy's <c>color_catalog_lookup.resolve_bambu_color</c> (alpha 00 -> "Clear",
        /// else match #RRGGBB + manufacturer "Bambu Lab" + material == detailed filament type).
        /// </summary>
        public static (string ColorName, string? ExtraColors, string? EffectType)? ResolveBambuddyColor(
            IReadOnlyList<ColorEntryResponse>? catalog,
            string? rgba,
            string? detailedFilamentType)
        {
            if (string.IsNullOrWhiteSpace(rgba)) return null;

            var clean = rgba.Trim().TrimStart('#').ToUpperInvariant();
            if (clean.Length == 8 && clean[6..8] == "00")
                return ("Clear", null, null);

            if (catalog == null || catalog.Count == 0 || clean.Length < 6) return null;

            var hexPrefix = $"#{clean[..6]}";
            var matches = catalog
                .Where(e => string.Equals(e.HexColor?.Trim(), hexPrefix, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(e.Manufacturer?.Trim(), BambuLabBrand, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(detailedFilamentType))
                matches = matches.Where(e => string.Equals(e.Material?.Trim(), detailedFilamentType.Trim(), StringComparison.OrdinalIgnoreCase));

            var entry = matches.OrderBy(e => e.Id).FirstOrDefault();
            if (entry == null) return null;

            return (entry.ColorName, entry.ExtraColors, entry.EffectType);
        }

        private static string? NormalizeHexId(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

        /// <summary>Empty spool weight (g) Bambuddy is given for a Bambu spool.</summary>
        public const int CoreWeight = 250;

        /// <summary>Filament weight (g) printed on the label; a tag without one is taken as a 1 kg spool.</summary>
        public static int LabelWeight(BambuFilamentInfo info) => info.SpoolWeight ?? 1000;

        /// <summary>Bambuddy prices by the kilogram; BambuMan's price is for the whole spool.</summary>
        public static decimal? CostPerKg(decimal? price, int labelWeight) => price.HasValue ? price.Value / (labelWeight / 1000m) : null;

        /// <summary>Map a scanned tag + matched catalog entry to a Bambuddy spool-create body, converting per-spool price to cost_per_kg.</summary>
        public static SpoolCreate BuildSpoolCreate(
            BambuFilamentInfo info,
            ExternalFilament? matched,
            decimal? price,
            string? location,
            (string ColorName, string? ExtraColors, string? EffectType)? bambuddyCatalogColor = null,
            int coreWeight = CoreWeight)
        {
            var labelWeight = LabelWeight(info);
            var costPerKg = CostPerKg(price, labelWeight);
            var (material, subtype, slicerFilament, slicerFilamentName) = DeriveFilament(info);

            var colorName = bambuddyCatalogColor?.ColorName
                ?? NormalizeColorName(matched?.Name, subtype)
                ?? info.Color;
            var extraColors = bambuddyCatalogColor?.ExtraColors ?? DeriveExtraColors(info, matched);
            var effectType = bambuddyCatalogColor?.EffectType ?? DeriveEffectType(subtype);

            return new SpoolCreate(
                material: material,
                subtype: new Option<string?>(subtype),
                colorName: new Option<string?>(colorName),
                rgba: new Option<string?>(info.Color),
                extraColors: extraColors == null ? default : new Option<string?>(extraColors),
                effectType: effectType == null ? default : new Option<string?>(effectType),
                brand: new Option<string?>(NormalizeBrand(matched?.Manufacturer)),
                labelWeight: new Option<int?>(labelWeight),
                coreWeight: new Option<int?>(coreWeight),
                slicerFilament: new Option<string?>(slicerFilament),
                slicerFilamentName: new Option<string?>(slicerFilamentName),
                nozzleTempMin: new Option<int?>((int?)info.MinTemperatureForHotend),
                nozzleTempMax: new Option<int?>((int?)info.MaxTemperatureForHotend),
                costPerKg: new Option<decimal?>(costPerKg),
                dataOrigin: new Option<string?>("nfc_scan"),
                tagType: new Option<string?>("bambu_rfid"),
                storageLocation: string.IsNullOrWhiteSpace(location) ? default : new Option<string?>(location.Trim()));
        }

        /// <summary>
        /// Derive Bambuddy's material / subtype / slicer-preset fields from a scanned tag, mirroring the server's own
        /// <c>create_spool_from_tray</c>: material = filament type; subtype = the detailed type minus the material
        /// prefix ("PLA Wood" → "Wood"; "ASA" → none); slicer_filament = the Bambu filament code, which is the tag's
        /// unique material id with a leading 'G' ("FA16" → "GFA16" = Bambu PLA Wood). Setting slicer_filament on
        /// create stops Bambuddy's edit form demanding a preset (and keeps our brand instead of it forcing "Bambu").
        /// </summary>
        public static (string material, string? subtype, string? slicerFilament, string? slicerFilamentName) DeriveFilament(BambuFilamentInfo info)
        {
            var material = info.FilamentType ?? "Unknown";
            string? subtype = null;
            var detailed = info.DetailedFilamentType;

            if (!string.IsNullOrEmpty(detailed))
            {
                var space = detailed.IndexOf(' ');
                if (space > 0)
                {
                    if (detailed[..space].EqualsCI(material)) subtype = detailed[(space + 1)..]; // "PLA Wood" -> "Wood"
                    else material = detailed;                                                    // "PETG-HF" style
                }
                else if (!detailed.EqualsCI(material))
                {
                    material = detailed;
                }
            }

            // Gradient / dual / tri-color variants aren't in the detailed type; the color-variant code carries them
            // ("A05-M*" = Silk Dual Color, other "*-M*" = Gradient, "*-T*" = Tri Color).
            var variant = info.MaterialVariantIdentifier;
            if (!string.IsNullOrEmpty(variant) && variant.Contains('-'))
            {
                var dash = variant.IndexOf('-');
                var colorCode = variant[(dash + 1)..];
                if (colorCode.StartsWith('M')) subtype = variant[..dash].EqualsCI("A05") ? "Dual Color" : "Gradient";
                else if (colorCode.StartsWith('T')) subtype = "Tri Color";
            }

            // "Aero" foaming variants (e.g. ASA Aero, PLA Aero) carry the variant in the slicer preset (GFB02 / GFA11),
            // so collapse to the base material with no subtype — matching Bambuddy's AMS taxonomy. Hyphenated grades
            // ("PETG-CF", "PA6-GF") don't end in " Aero" and are left intact.
            const string aeroSuffix = " Aero";
            if (!string.IsNullOrEmpty(detailed) && detailed.EndsWith(aeroSuffix, StringComparison.OrdinalIgnoreCase))
            {
                material = detailed[..^aeroSuffix.Length].Trim();
                subtype = null;
            }

            // tray_info_idx = "G" + unique material id (e.g. "FA16" -> "GFA16"); name falls back to "Bambu <detailed>".
            var slicerFilament = string.IsNullOrEmpty(info.UniqueMaterialIdentifier) ? null : $"G{info.UniqueMaterialIdentifier}";
            var slicerFilamentName = slicerFilament == null ? null : (string.IsNullOrEmpty(detailed) ? null : $"Bambu {detailed}");

            return (material, subtype, slicerFilament, slicerFilamentName);
        }

        private void OnSpoolInventoried(SpoolResponse spool, BambuFilamentInfo info, string? prefillLocation = null)
        {
            currentSpool = spool;
            currentInfo = info;
            RaiseSpoolFound(BuildSpoolFound(spool, info, prefillLocation), info);
        }

        private SpoolFound BuildSpoolFound(SpoolResponse s, BambuFilamentInfo info, string? prefillLocation = null)
        {
            // Gross weight = label_weight + core_weight - weight_used; net weight omits core_weight.
            var core = s.CoreWeight ?? DefaultEmptyWeight;
            decimal? weight = (s.LabelWeight ?? 0) + (IncludeEmptyWeightInScan ? core : 0) - s.WeightUsed.GetValueOrDefault();
            decimal? price = s.CostPerKg.HasValue && s.LabelWeight.HasValue ? s.CostPerKg.Value * (s.LabelWeight.Value / 1000m) : null;

            var subtype = !string.IsNullOrWhiteSpace(s.Subtype) ? s.Subtype.Trim() : DeriveFilament(info).subtype;

            return new SpoolFound(
                Material: s.Material,
                TrayUid: info.TrayUid ?? s.TrayUuid,
                Weight: weight,
                EmptyWeight: (decimal?)core,
                Price: price,
                BuyDate: null,
                LotNr: null,
                Location: prefillLocation ?? s.StorageLocation,
                Subtype: subtype);
        }

        private void AddToCache(SpoolResponse spool)
        {
            lock (spoolLock)
            {
                var index = cachedSpools.FindIndex(x => x.Id == spool.Id);
                if (index >= 0) cachedSpools[index] = spool;
                else cachedSpools.Add(spool);
            }
        }
    }
}
