using BambuMan.Shared.Enums;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Matcher;
using BambuMan.Shared.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SpoolMan.Api.Client;
using SpoolMan.Api.Model;
using System.Text.RegularExpressions;

namespace BambuMan.Shared.Services
{
    /// <summary>
    /// Multi-database filament catalog service supporting:
    /// 1) BambuMan's embedded SpoolmanDB (offline default),
    /// 2) Open Filament Database (OFD, https://openfilamentdatabase.org),
    /// 3) SpoolmanDB-Community, and
    /// 4) A local learning per-barcode cache (mirroring filament_to_bambuddy).
    /// </summary>
    public class FilamentCatalogService
    {
        public const string OfdAllUrl = "https://api.openfilamentdatabase.org/json/all.json";
        public const string SpoolmanCommunityUrl = "https://icezaza2543.github.io/SpoolmanDB-Community/filaments.json";

        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
        private static readonly string[] BambuddyMaterials =
            ["PLA", "PETG", "ABS", "TPU", "ASA", "PC", "PA", "PVA", "HIPS", "PA-CF", "PETG-CF", "PLA-CF"];
        private static readonly string[] NylonAliases = ["NYLON", "PA6", "PA12", "PA66"];

        private readonly HttpClient httpClient;
        private readonly Lock cacheLock = new();

        private OfdIndex? ofdIndex;
        private DateTime ofdLoadedAt;
        private CommunityIndex? communityIndex;
        private DateTime communityLoadedAt;
        private Dictionary<string, BarcodeFilamentMatch>? learnedBarcodes;

        public FilamentCatalogService(HttpClient? httpClient = null)
        {
            this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        }

        /// <summary>Directory used to persist downloaded OFD/SpoolmanDB-Community indexes and learned barcodes.</summary>
        public string? CacheDirectory { get; set; }

        public Action<LogLevel, string>? LogAction { get; set; }

        public record CatalogCacheStatus(
            int OfdBarcodeCount,
            DateTime? OfdUpdatedUtc,
            int CommunityBarcodeCount,
            DateTime? CommunityUpdatedUtc,
            int LearnedBarcodeCount);

        /// <summary>Snapshot of local offline caches for the Settings UI.</summary>
        public CatalogCacheStatus GetCacheStatus()
        {
            lock (cacheLock)
            {
                EnsureLearnedCacheLoaded();

                var ofdPath = CacheFilePath("ofd-index.json");
                var ofdTime = ofdLoadedAt != default ? ofdLoadedAt : (ofdPath != null && File.Exists(ofdPath) ? File.GetLastWriteTimeUtc(ofdPath) : (DateTime?)null);
                var ofdCount = ofdIndex?.ByGtin.Count ?? (ofdPath != null && File.Exists(ofdPath) ? LoadJsonFile<OfdIndex>("ofd-index.json")?.ByGtin.Count ?? 0 : 0);

                var commPath = CacheFilePath("spoolmandb-community-index.json");
                var commTime = communityLoadedAt != default ? communityLoadedAt : (commPath != null && File.Exists(commPath) ? File.GetLastWriteTimeUtc(commPath) : (DateTime?)null);
                var commCount = communityIndex?.ByGtin.Count ?? (commPath != null && File.Exists(commPath) ? LoadJsonFile<CommunityIndex>("spoolmandb-community-index.json")?.ByGtin.Count ?? 0 : 0);

                return new CatalogCacheStatus(ofdCount, ofdTime, commCount, commTime, learnedBarcodes?.Count ?? 0);
            }
        }

        /// <summary>Force-refresh OFD and SpoolmanDB-Community indexes from upstream and persist to disk.</summary>
        public async Task<(bool ok, CatalogCacheStatus status, string? error)> RefreshOnlineDatabasesAsync(CancellationToken cancellationToken = default)
        {
            lock (cacheLock)
            {
                ofdIndex = null;
                ofdLoadedAt = default;
                communityIndex = null;
                communityLoadedAt = default;
            }

            DeleteCacheFile("ofd-index.json");
            DeleteCacheFile("spoolmandb-community-index.json");

            var ofd = await EnsureOfdIndexAsync(cancellationToken);
            var comm = await EnsureCommunityIndexAsync(cancellationToken);
            var status = GetCacheStatus();

            if (ofd == null && comm == null)
                return (false, status, "Could not reach Open Filament Database or SpoolmanDB-Community.");

            return (true, status, null);
        }

        /// <summary>Clear cached database files (and optionally learned barcodes).</summary>
        public void ClearCaches(bool includeLearnedBarcodes = true)
        {
            lock (cacheLock)
            {
                ofdIndex = null;
                ofdLoadedAt = default;
                communityIndex = null;
                communityLoadedAt = default;
                if (includeLearnedBarcodes) learnedBarcodes = new Dictionary<string, BarcodeFilamentMatch>(StringComparer.OrdinalIgnoreCase);
            }

            DeleteCacheFile("ofd-index.json");
            DeleteCacheFile("spoolmandb-community-index.json");
            if (includeLearnedBarcodes) DeleteCacheFile("barcode-cache.json");
        }

        /// <summary>
        /// Search across the selected filament database(s) by brand, material, subtype, or colour name
        /// (e.g. to pre-fill custom NFC tag creation without scanning a barcode).
        /// Runs on a background thread so large offline JSON caches never freeze the UI thread.
        /// </summary>
        public Task<List<BarcodeFilamentMatch>> SearchCatalogAsync(string query, FilamentCatalogSource source, int limit = 25, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(query)) return Task.FromResult(new List<BarcodeFilamentMatch>());
            return Task.Run(() => SearchCatalogCoreAsync(query, source, limit, cancellationToken), cancellationToken);
        }

        private async Task<List<BarcodeFilamentMatch>> SearchCatalogCoreAsync(string query, FilamentCatalogSource source, int limit, CancellationToken cancellationToken)
        {
            var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var results = new List<BarcodeFilamentMatch>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(BarcodeFilamentMatch m)
            {
                if (results.Count >= limit) return;
                var haystack = $"{m.Brand} {m.Material} {m.Subtype} {m.ColorName}";
                if (!terms.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase))) return;

                var key = $"{m.Brand}|{m.Material}|{m.Subtype}|{m.ColorName}|{m.Rgba}";
                if (seen.Add(key)) results.Add(FinalizeMatch(Clone(m)));
            }

            // 1. Search OFD / Community if selected (or cached)
            if (source is FilamentCatalogSource.OpenFilamentDatabase or FilamentCatalogSource.Combined)
            {
                var ofd = await EnsureOfdIndexAsync(cancellationToken);
                if (ofd != null)
                {
                    foreach (var m in ofd.ByGtin.Values) TryAdd(m);
                    foreach (var m in ofd.ByArticle.Values) TryAdd(m);
                }
            }

            if (source is FilamentCatalogSource.SpoolmanDbCommunity or FilamentCatalogSource.Combined)
            {
                var comm = await EnsureCommunityIndexAsync(cancellationToken);
                if (comm != null)
                {
                    foreach (var m in comm.ByGtin.Values) TryAdd(m);
                    foreach (var m in comm.BySku.Values) TryAdd(m);
                }
            }

            // 2. Always include embedded SpoolmanDB (instant, offline, complete Bambu Lab catalog)
            if (results.Count < limit)
            {
                foreach (var f in ExternalFilamentMatcher.LoadEmbeddedFilaments())
                {
                    var subtype = f.Finish?.ToString();
                    TryAdd(new BarcodeFilamentMatch
                    {
                        Source = "spoolmandb",
                        Brand = f.Manufacturer,
                        Material = f.Material,
                        Subtype = subtype,
                        ColorName = f.Name,
                        Rgba = NormalizeRgba(f.ColorHex),
                        LabelWeight = (int)f.Weight,
                        CoreWeight = f.SpoolWeight.HasValue ? (int)f.SpoolWeight.Value : BambuddyManager.CoreWeight,
                        NozzleTempMin = f.ExtruderTemp,
                        NozzleTempMax = f.ExtruderTemp
                    });
                    if (results.Count >= limit) break;
                }
            }

            return results;
        }

        private void DeleteCacheFile(string fileName)
        {
            var path = CacheFilePath(fileName);
            if (path == null) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        }

        #region Barcode classification & canonicalization

        /// <summary>Canonical GTIN digits with leading zeros stripped.</summary>
        public static string CanonicalGtin(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var digits = Regex.Replace(raw, @"\D", "");
            var stripped = digits.TrimStart('0');
            return string.IsNullOrEmpty(stripped) && digits.Length > 0 ? "0" : stripped;
        }

        /// <summary>Validates standard GTIN-8/12/13/14 (or zero-stripped 7..14 digit) check digit.</summary>
        public static bool IsValidGtinChecksum(string digits)
        {
            if (string.IsNullOrEmpty(digits) || digits.Length < 2 || !digits.All(char.IsDigit)) return false;

            var padded = digits.PadLeft(14, '0');
            var check = padded[^1] - '0';
            var total = 0;

            for (var i = 0; i < padded.Length - 1; i++)
            {
                var digit = padded[padded.Length - 2 - i] - '0';
                total += digit * (i % 2 == 0 ? 3 : 1);
            }

            return (10 - (total % 10)) % 10 == check;
        }

        /// <summary>Classify a scanned code as ("gtin", canonicalDigits) or ("sku", trimmedUpper).</summary>
        public static (string Code, string Kind) ClassifyCode(string? raw)
        {
            var canonical = CanonicalGtin(raw);
            if (canonical.Length is >= 7 and <= 14 && IsValidGtinChecksum(canonical))
                return (canonical, "gtin");

            return ((raw ?? string.Empty).Trim().ToUpperInvariant(), "sku");
        }

        /// <summary>Normalize a material name to Bambuddy's preferred spelling ("Nylon" -> "PA", "PA6-CF" -> "PA-CF").</summary>
        public static string CanonicalMaterial(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "PLA";

            var trimmed = raw.Trim();
            var upper = Regex.Replace(trimmed.ToUpperInvariant(), @"\s+", "-");

            if (BambuddyMaterials.Contains(upper)) return upper;
            if (NylonAliases.Contains(upper)) return "PA";
            if (NylonAliases.Any(n => upper == $"{n}-CF")) return "PA-CF";

            return trimmed.Length > 50 ? trimmed[..50] : trimmed;
        }

        /// <summary>Normalize a 6- or 8-char color hex string to uppercase 8-char RRGGBBAA.</summary>
        public static string? NormalizeRgba(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;

            var clean = hex.Trim().TrimStart('#').ToUpperInvariant();
            if (clean.Length == 6 && clean.All(Uri.IsHexDigit)) return clean + "FF";
            if (clean.Length == 8 && clean.All(Uri.IsHexDigit)) return clean;

            return null;
        }

        /// <summary>Strip the material word from a filament product line ("PLA Matte" -> "Matte").</summary>
        public static string? ExtractSubtype(string? filamentName, string? material)
        {
            if (string.IsNullOrWhiteSpace(filamentName)) return null;

            var s = filamentName.Trim();
            if (!string.IsNullOrWhiteSpace(material))
                s = Regex.Replace(s, $@"(?<![A-Za-z0-9]){Regex.Escape(material)}(?![A-Za-z0-9])", "", RegexOptions.IgnoreCase);

            s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '+');
            return string.IsNullOrEmpty(s) ? null : s;
        }

        #endregion

        #region Barcode Lookup

        /// <summary>
        /// Look up a barcode (GTIN/EAN/UPC) or manufacturer SKU across:
        /// 1) local learned barcode cache,
        /// 2) the configured catalog source(s) (OFD, SpoolmanDB-Community, or Combined).
        /// Runs on a background thread so loading/parsing large offline JSON caches never blocks the UI thread.
        /// </summary>
        public Task<BarcodeFilamentMatch?> LookupBarcodeAsync(string rawCode, FilamentCatalogSource source, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rawCode)) return Task.FromResult<BarcodeFilamentMatch?>(null);
            return Task.Run(() => LookupBarcodeCoreAsync(rawCode, source, cancellationToken), cancellationToken);
        }

        private async Task<BarcodeFilamentMatch?> LookupBarcodeCoreAsync(string rawCode, FilamentCatalogSource source, CancellationToken cancellationToken)
        {
            var (code, kind) = ClassifyCode(rawCode);
            if (string.IsNullOrEmpty(code)) return null;

            // 1. Learned local cache always wins first (instant, offline, includes user edits).
            var learned = GetLearnedBarcode(code);
            if (learned != null)
            {
                learned.Code = code;
                learned.CodeKind = kind;
                return learned;
            }

            BarcodeFilamentMatch? ofdHit = null;
            BarcodeFilamentMatch? communityHit = null;

            var useOfd = source is FilamentCatalogSource.OpenFilamentDatabase or FilamentCatalogSource.Combined or FilamentCatalogSource.SpoolmanDb;
            var useCommunity = source is FilamentCatalogSource.SpoolmanDbCommunity or FilamentCatalogSource.Combined or FilamentCatalogSource.SpoolmanDb;

            if (source == FilamentCatalogSource.SpoolmanDbCommunity)
            {
                communityHit = await LookupCommunityAsync(code, kind, cancellationToken);
            }
            else if (source == FilamentCatalogSource.OpenFilamentDatabase)
            {
                ofdHit = await LookupOfdAsync(code, kind, cancellationToken);
            }
            else
            {
                // Combined or SpoolmanDb default for barcode scanning: try OFD first (best GTIN coverage), then SpoolmanDB-Community & merge.
                if (useOfd) ofdHit = await LookupOfdAsync(code, kind, cancellationToken);
                if (useCommunity) communityHit = await LookupCommunityAsync(code, kind, cancellationToken);
            }

            var merged = MergeMatches(ofdHit, communityHit, code, kind);
            if (merged != null) return FinalizeMatch(merged);

            // Last-resort check against BambuMan's embedded Bambu Lab 5-digit SKU code map (e.g. "10100" -> PLA Basic Jade White).
            var embeddedHit = LookupEmbeddedBambuSku(code);
            return embeddedHit != null ? FinalizeMatch(embeddedHit) : null;
        }

        public void SaveLearnedBarcode(string rawCode, BarcodeFilamentMatch match)
        {
            var (code, kind) = ClassifyCode(rawCode);
            if (string.IsNullOrEmpty(code)) return;

            var copy = new BarcodeFilamentMatch
            {
                Code = code,
                CodeKind = kind,
                Source = "cache",
                Brand = match.Brand,
                Material = CanonicalMaterial(match.Material),
                Subtype = match.Subtype,
                ColorName = match.ColorName,
                Rgba = NormalizeRgba(match.Rgba),
                ExtraColors = match.ExtraColors,
                EffectType = match.EffectType ?? BambuddyManager.DeriveEffectType(match.Subtype),
                LabelWeight = match.LabelWeight > 0 ? match.LabelWeight : 1000,
                CoreWeight = match.CoreWeight,
                NozzleTempMin = match.NozzleTempMin,
                NozzleTempMax = match.NozzleTempMax
            };

            lock (cacheLock)
            {
                EnsureLearnedCacheLoaded();
                learnedBarcodes![code] = copy;
                SaveJsonFile("barcode-cache.json", learnedBarcodes);
            }
        }

        private BarcodeFilamentMatch? GetLearnedBarcode(string code)
        {
            lock (cacheLock)
            {
                EnsureLearnedCacheLoaded();
                if (!learnedBarcodes!.TryGetValue(code, out var found)) return null;

                return new BarcodeFilamentMatch
                {
                    Code = found.Code,
                    CodeKind = found.CodeKind,
                    Source = "cache",
                    Brand = found.Brand,
                    Material = found.Material,
                    Subtype = found.Subtype,
                    ColorName = found.ColorName,
                    Rgba = found.Rgba,
                    ExtraColors = found.ExtraColors,
                    EffectType = found.EffectType,
                    LabelWeight = found.LabelWeight,
                    CoreWeight = found.CoreWeight,
                    NozzleTempMin = found.NozzleTempMin,
                    NozzleTempMax = found.NozzleTempMax
                };
            }
        }

        private void EnsureLearnedCacheLoaded()
        {
            if (learnedBarcodes != null) return;

            learnedBarcodes = LoadJsonFile<Dictionary<string, BarcodeFilamentMatch>>("barcode-cache.json")
                ?? new Dictionary<string, BarcodeFilamentMatch>(StringComparer.OrdinalIgnoreCase);

            // Re-wrap with case-insensitive comparer after JSON deserialization.
            learnedBarcodes = new Dictionary<string, BarcodeFilamentMatch>(learnedBarcodes, StringComparer.OrdinalIgnoreCase);
        }

        #endregion

        #region NFC Filament List Enrichment

        /// <summary>
        /// Returns the Bambu Lab filament catalog for NFC tag matching based on the selected <paramref name="source"/>.
        /// Always preserves BambuMan's embedded SpoolmanDB as baseline/fallback so offline NFC scanning never fails.
        /// </summary>
        public async Task<List<ExternalFilament>> GetBambuFilamentsAsync(FilamentCatalogSource source, CancellationToken cancellationToken = default)
        {
            var embedded = ExternalFilamentMatcher.LoadEmbeddedFilaments();
            if (source == FilamentCatalogSource.SpoolmanDb) return embedded;

            var result = new List<ExternalFilament>();

            if (source is FilamentCatalogSource.OpenFilamentDatabase or FilamentCatalogSource.Combined)
            {
                var ofd = await EnsureOfdIndexAsync(cancellationToken);
                if (ofd != null) result.AddRange(ofd.BambuExternalFilaments);
            }

            if (source is FilamentCatalogSource.SpoolmanDbCommunity or FilamentCatalogSource.Combined)
            {
                var community = await EnsureCommunityIndexAsync(cancellationToken);
                if (community != null)
                {
                    foreach (var item in community.BambuExternalFilaments)
                    {
                        if (result.All(x => !x.Id.EqualsCI(item.Id))) result.Add(item);
                    }
                }
            }

            // Fill any remaining entries from embedded SpoolmanDB so known Bambu tags always resolve.
            foreach (var item in embedded)
            {
                if (result.All(x => !x.Id.EqualsCI(item.Id) && !(x.Material.EqualsCI(item.Material) && x.Name.EqualsCI(item.Name) && x.ColorHex.EqualsCI(item.ColorHex))))
                    result.Add(item);
            }

            return result.Count > 0 ? result : embedded;
        }

        #endregion

        #region Open Filament Database (OFD)

        private async Task<BarcodeFilamentMatch?> LookupOfdAsync(string code, string kind, CancellationToken cancellationToken)
        {
            var index = await EnsureOfdIndexAsync(cancellationToken);
            if (index == null) return null;

            var dict = kind == "gtin" ? index.ByGtin : index.ByArticle;
            return dict.TryGetValue(code, out var match) ? Clone(match) : null;
        }

        private async Task<OfdIndex?> EnsureOfdIndexAsync(CancellationToken cancellationToken)
        {
            lock (cacheLock)
            {
                if (ofdIndex != null && DateTime.UtcNow - ofdLoadedAt < CacheTtl) return ofdIndex;
            }

            // Try on-disk cache if fresh.
            var diskPath = CacheFilePath("ofd-index.json");
            if (diskPath != null && File.Exists(diskPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(diskPath) < CacheTtl)
            {
                var cached = LoadJsonFile<OfdIndex>("ofd-index.json");
                if (cached != null)
                {
                    lock (cacheLock)
                    {
                        ofdIndex = cached;
                        ofdLoadedAt = File.GetLastWriteTimeUtc(diskPath);
                    }
                    return cached;
                }
            }

            try
            {
                LogAction?.Invoke(LogLevel.Information, "Downloading Open Filament Database index...");
                var json = await httpClient.GetStringAsync(OfdAllUrl, cancellationToken);
                var parsed = ParseOfdJson(json);

                lock (cacheLock)
                {
                    ofdIndex = parsed;
                    ofdLoadedAt = DateTime.UtcNow;
                }

                SaveJsonFile("ofd-index.json", parsed);
                LogAction?.Invoke(LogLevel.Information, $"Loaded OFD index: {parsed.ByGtin.Count} barcodes, {parsed.ByArticle.Count} SKUs");
                return parsed;
            }
            catch (Exception ex)
            {
                LogAction?.Invoke(LogLevel.Warning, $"OFD download failed: {ex.Message}");

                // Fall back to stale disk cache if available.
                var stale = LoadJsonFile<OfdIndex>("ofd-index.json");
                if (stale != null)
                {
                    lock (cacheLock)
                    {
                        ofdIndex = stale;
                        ofdLoadedAt = DateTime.UtcNow - CacheTtl + TimeSpan.FromMinutes(15);
                    }
                    return stale;
                }

                return null;
            }
        }

        /// <summary>Parse the OFD <c>all.json</c> dump into GTIN, SKU, and Bambu Lab external-filament indexes.</summary>
        public static OfdIndex ParseOfdJson(string json)
        {
            var root = JObject.Parse(json);
            var brands = ToIdMap(root["brands"] as JArray);
            var filaments = ToIdMap(root["filaments"] as JArray);
            var variants = ToIdMap(root["variants"] as JArray);

            var byGtin = new Dictionary<string, BarcodeFilamentMatch>(StringComparer.OrdinalIgnoreCase);
            var byArticle = new Dictionary<string, BarcodeFilamentMatch>(StringComparer.OrdinalIgnoreCase);
            var bambuFilaments = new List<ExternalFilament>();

            foreach (var sizeToken in root["sizes"] as JArray ?? [])
            {
                if (sizeToken is not JObject size) continue;

                var gtin = size.Value<string>("gtin");
                var article = size.Value<string>("article_number");
                if (string.IsNullOrWhiteSpace(gtin) && string.IsNullOrWhiteSpace(article)) continue;

                var variantId = size["variant_id"]?.ToString();
                if (variantId == null || !variants.TryGetValue(variantId, out var variant)) continue;

                var filamentId = variant["filament_id"]?.ToString();
                if (filamentId == null || !filaments.TryGetValue(filamentId, out var filament)) continue;

                var brandId = filament["brand_id"]?.ToString();
                var brandObj = brandId != null && brands.TryGetValue(brandId, out var b) ? b : null;

                var brandName = brandObj?.Value<string>("name") ?? string.Empty;
                var material = CanonicalMaterial(filament.Value<string>("material"));
                var filamentName = filament.Value<string>("name");
                var subtype = ExtractSubtype(filamentName, material);
                var colorName = variant.Value<string>("name");
                var (rgba, extraColors) = ParseColorArrayOrString(variant["color_hex"]);
                var weight = (int)Math.Round(size.Value<double?>("filament_weight") ?? 1000d);
                if (weight <= 0) weight = 1000;

                var minTemp = filament.Value<int?>("min_print_temperature");
                var maxTemp = filament.Value<int?>("max_print_temperature");

                var match = new BarcodeFilamentMatch
                {
                    Source = "ofd",
                    Brand = brandName,
                    Material = material,
                    Subtype = subtype,
                    ColorName = colorName,
                    Rgba = rgba,
                    ExtraColors = extraColors,
                    EffectType = BambuddyManager.DeriveEffectType(subtype),
                    LabelWeight = weight,
                    CoreWeight = (int?)Math.Round(size.Value<double?>("empty_spool_weight") ?? 0d) is > 0 and var cw ? cw : null,
                    NozzleTempMin = minTemp,
                    NozzleTempMax = maxTemp
                };

                if (!string.IsNullOrWhiteSpace(gtin))
                {
                    var key = CanonicalGtin(gtin);
                    if (!string.IsNullOrEmpty(key) && !byGtin.ContainsKey(key)) byGtin[key] = match;
                }

                if (!string.IsNullOrWhiteSpace(article))
                {
                    var key = article.Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(key) && !byArticle.ContainsKey(key)) byArticle[key] = match;
                }
            }

            // Build Bambu Lab ExternalFilament entries from OFD for optional NFC catalog matching.
            foreach (var variant in variants.Values)
            {
                var filamentId = variant["filament_id"]?.ToString();
                if (filamentId == null || !filaments.TryGetValue(filamentId, out var filament)) continue;

                var brandId = filament["brand_id"]?.ToString();
                var brandName = brandId != null && brands.TryGetValue(brandId, out var b) ? b.Value<string>("name") : null;
                if (brandName == null || !brandName.Contains("Bambu", StringComparison.OrdinalIgnoreCase)) continue;

                var material = CanonicalMaterial(filament.Value<string>("material"));
                var subtype = ExtractSubtype(filament.Value<string>("name"), material);
                var colorName = variant.Value<string>("name") ?? "Unknown";
                var (rgba, _) = ParseColorArrayOrString(variant["color_hex"]);
                var hex6 = rgba is { Length: >= 6 } ? rgba[..6] : null;
                var displayName = string.IsNullOrWhiteSpace(subtype) || subtype.EqualsCI("Basic") ? colorName : $"{subtype} {colorName}";
                var id = $"ofd_{variant["id"]}";

                var finish = subtype?.EqualsCI("Matte") == true ? Finish.Matte
                    : (subtype?.ContainsCI("Silk") == true || subtype?.ContainsCI("Metal") == true || subtype?.ContainsCI("Galaxy") == true) ? Finish.Glossy
                    : (Finish?)null;

                bambuFilaments.Add(new ExternalFilament(
                    id: id,
                    manufacturer: BambuddyManager.BambuLabBrand,
                    name: displayName,
                    material: material,
                    density: (decimal)(filament.Value<double?>("density") ?? 1.24d),
                    weight: 1000m,
                    diameter: (decimal)(filament.Value<double?>("diameter") ?? 1.75d),
                    spoolWeight: new Option<decimal?>(250m),
                    colorHex: new Option<string?>(hex6),
                    extruderTemp: new Option<int?>(filament.Value<int?>("min_print_temperature")),
                    bedTemp: new Option<int?>(filament.Value<int?>("min_bed_temperature")),
                    finish: new Option<Finish?>(finish),
                    translucent: new Option<bool?>(subtype?.ContainsCI("Translucent") == true || subtype?.ContainsCI("Transparent") == true),
                    glow: new Option<bool?>(subtype?.ContainsCI("Glow") == true)));
            }

            return new OfdIndex { ByGtin = byGtin, ByArticle = byArticle, BambuExternalFilaments = bambuFilaments };
        }

        #endregion

        #region SpoolmanDB-Community

        private async Task<BarcodeFilamentMatch?> LookupCommunityAsync(string code, string kind, CancellationToken cancellationToken)
        {
            var index = await EnsureCommunityIndexAsync(cancellationToken);
            if (index == null) return null;

            var dict = kind == "gtin" ? index.ByGtin : index.BySku;
            return dict.TryGetValue(code, out var match) ? Clone(match) : null;
        }

        private async Task<CommunityIndex?> EnsureCommunityIndexAsync(CancellationToken cancellationToken)
        {
            lock (cacheLock)
            {
                if (communityIndex != null && DateTime.UtcNow - communityLoadedAt < CacheTtl) return communityIndex;
            }

            var diskPath = CacheFilePath("spoolmandb-community-index.json");
            if (diskPath != null && File.Exists(diskPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(diskPath) < CacheTtl)
            {
                var cached = LoadJsonFile<CommunityIndex>("spoolmandb-community-index.json");
                if (cached != null)
                {
                    lock (cacheLock)
                    {
                        communityIndex = cached;
                        communityLoadedAt = File.GetLastWriteTimeUtc(diskPath);
                    }
                    return cached;
                }
            }

            try
            {
                LogAction?.Invoke(LogLevel.Information, "Downloading SpoolmanDB-Community index...");
                var json = await httpClient.GetStringAsync(SpoolmanCommunityUrl, cancellationToken);
                var parsed = ParseSpoolmanCommunityJson(json);

                lock (cacheLock)
                {
                    communityIndex = parsed;
                    communityLoadedAt = DateTime.UtcNow;
                }

                SaveJsonFile("spoolmandb-community-index.json", parsed);
                LogAction?.Invoke(LogLevel.Information, $"Loaded SpoolmanDB-Community: {parsed.ByGtin.Count} barcodes, {parsed.BySku.Count} SKUs");
                return parsed;
            }
            catch (Exception ex)
            {
                LogAction?.Invoke(LogLevel.Warning, $"SpoolmanDB-Community download failed: {ex.Message}");

                var stale = LoadJsonFile<CommunityIndex>("spoolmandb-community-index.json");
                if (stale != null)
                {
                    lock (cacheLock)
                    {
                        communityIndex = stale;
                        communityLoadedAt = DateTime.UtcNow - CacheTtl + TimeSpan.FromMinutes(15);
                    }
                    return stale;
                }

                return null;
            }
        }

        /// <summary>Parse SpoolmanDB-Community <c>filaments.json</c> into barcode/SKU and Bambu external-filament indexes.</summary>
        public static CommunityIndex ParseSpoolmanCommunityJson(string json)
        {
            var array = JArray.Parse(json);
            var byGtin = new Dictionary<string, BarcodeFilamentMatch>(StringComparer.OrdinalIgnoreCase);
            var bySku = new Dictionary<string, BarcodeFilamentMatch>(StringComparer.OrdinalIgnoreCase);
            var bambuFilaments = new List<ExternalFilament>();

            foreach (var token in array)
            {
                if (token is not JObject obj) continue;

                var manufacturer = obj.Value<string>("manufacturer") ?? string.Empty;
                var name = obj.Value<string>("name") ?? string.Empty;
                var material = CanonicalMaterial(obj.Value<string>("material"));
                var finish = obj.Value<string>("finish");
                var weight = (int)Math.Round(obj.Value<double?>("weight") ?? 1000d);
                if (weight <= 0) weight = 1000;

                var (rgba, extraColors) = ParseColorArrayOrString(obj["color_hexes"] ?? obj["color_hex"]);
                var range = obj["extruder_temp_range"] as JArray;
                var minTemp = range is { Count: >= 1 } ? range[0].Value<int?>() : obj.Value<int?>("extruder_temp");
                var maxTemp = range is { Count: >= 2 } ? range[1].Value<int?>() : obj.Value<int?>("extruder_temp");

                var subtype = finish is { Length: > 0 } ? char.ToUpperInvariant(finish[0]) + finish[1..] : null;
                var colorName = BambuddyManager.NormalizeColorName(name, subtype);

                var match = new BarcodeFilamentMatch
                {
                    Source = "spoolmandb-community",
                    Brand = manufacturer,
                    Material = material,
                    Subtype = subtype,
                    ColorName = colorName,
                    Rgba = rgba,
                    ExtraColors = extraColors,
                    EffectType = BambuddyManager.DeriveEffectType(subtype ?? finish),
                    LabelWeight = weight,
                    CoreWeight = obj.Value<int?>("spool_weight"),
                    NozzleTempMin = minTemp,
                    NozzleTempMax = maxTemp
                };

                foreach (var ean in ReadStringList(obj["eans"]).Concat(ReadStringList(obj["eans_refill"])))
                {
                    var key = CanonicalGtin(ean);
                    if (!string.IsNullOrEmpty(key) && !byGtin.ContainsKey(key)) byGtin[key] = match;
                }

                foreach (var sku in ReadStringList(obj["codes"]))
                {
                    var key = sku.Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(key) && !bySku.ContainsKey(key)) bySku[key] = match;
                }

                if (manufacturer.Contains("Bambu", StringComparison.OrdinalIgnoreCase))
                {
                    var id = obj.Value<string>("id") ?? $"smdb_{bambuFilaments.Count}";
                    var colorHex = obj.Value<string>("color_hex");
                    var colorHexes = obj["color_hexes"]?.ToObject<List<string>>();

                    bambuFilaments.Add(new ExternalFilament(
                        id: id,
                        manufacturer: BambuddyManager.BambuLabBrand,
                        name: name,
                        material: material,
                        density: (decimal)(obj.Value<double?>("density") ?? 1.24d),
                        weight: weight,
                        diameter: (decimal)(obj.Value<double?>("diameter") ?? 1.75d),
                        spoolWeight: new Option<decimal?>(obj.Value<decimal?>("spool_weight")),
                        colorHex: new Option<string?>(colorHex),
                        colorHexes: new Option<List<string>?>(colorHexes),
                        extruderTemp: new Option<int?>(obj.Value<int?>("extruder_temp")),
                        bedTemp: new Option<int?>(obj.Value<int?>("bed_temp")),
                        finish: new Option<Finish?>(FinishValueConverter.FromStringOrDefault(finish ?? "")),
                        translucent: new Option<bool?>(obj.Value<bool?>("translucent")),
                        glow: new Option<bool?>(obj.Value<bool?>("glow"))));
                }
            }

            return new CommunityIndex { ByGtin = byGtin, BySku = bySku, BambuExternalFilaments = bambuFilaments };
        }

        #endregion

        #region Helpers

        private static BarcodeFilamentMatch? LookupEmbeddedBambuSku(string code)
        {
            var variantEntry = FilamentMatchOverrides.Internal.FilamentCodes
                .FirstOrDefault(kv => kv.Value.EqualsCI(code));

            if (string.IsNullOrEmpty(variantEntry.Key)) return null;

            return new BarcodeFilamentMatch
            {
                Code = code,
                CodeKind = "sku",
                Source = "spoolmandb",
                Brand = BambuddyManager.BambuLabBrand,
                Material = "PLA",
                LabelWeight = 1000,
                CoreWeight = BambuddyManager.CoreWeight
            };
        }

        private static BarcodeFilamentMatch? MergeMatches(BarcodeFilamentMatch? primary, BarcodeFilamentMatch? secondary, string code, string kind)
        {
            if (primary == null && secondary == null) return null;
            if (primary == null)
            {
                secondary!.Code = code;
                secondary.CodeKind = kind;
                return secondary;
            }
            if (secondary == null)
            {
                primary.Code = code;
                primary.CodeKind = kind;
                return primary;
            }

            return new BarcodeFilamentMatch
            {
                Code = code,
                CodeKind = kind,
                Source = $"{primary.Source}+{secondary.Source}",
                Brand = !string.IsNullOrWhiteSpace(primary.Brand) ? primary.Brand : secondary.Brand,
                Material = !string.IsNullOrWhiteSpace(primary.Material) ? primary.Material : secondary.Material,
                Subtype = primary.Subtype ?? secondary.Subtype,
                ColorName = primary.ColorName ?? secondary.ColorName,
                Rgba = primary.Rgba ?? secondary.Rgba,
                ExtraColors = primary.ExtraColors ?? secondary.ExtraColors,
                EffectType = primary.EffectType ?? secondary.EffectType,
                LabelWeight = primary.LabelWeight > 0 ? primary.LabelWeight : secondary.LabelWeight,
                CoreWeight = primary.CoreWeight ?? secondary.CoreWeight,
                NozzleTempMin = primary.NozzleTempMin ?? secondary.NozzleTempMin,
                NozzleTempMax = primary.NozzleTempMax ?? secondary.NozzleTempMax
            };
        }

        private static BarcodeFilamentMatch FinalizeMatch(BarcodeFilamentMatch match)
        {
            match.Brand = string.IsNullOrWhiteSpace(match.Brand) ? string.Empty : BambuddyManager.NormalizeBrand(match.Brand);
            match.Material = CanonicalMaterial(match.Material);
            match.ColorName = BambuddyManager.NormalizeColorName(match.ColorName, match.Subtype);
            match.Rgba = NormalizeRgba(match.Rgba);
            match.EffectType ??= BambuddyManager.DeriveEffectType(match.Subtype);
            if (match.LabelWeight <= 0) match.LabelWeight = 1000;
            return match;
        }

        private static BarcodeFilamentMatch Clone(BarcodeFilamentMatch m) => new()
        {
            Code = m.Code,
            CodeKind = m.CodeKind,
            Source = m.Source,
            Brand = m.Brand,
            Material = m.Material,
            Subtype = m.Subtype,
            ColorName = m.ColorName,
            Rgba = m.Rgba,
            ExtraColors = m.ExtraColors,
            EffectType = m.EffectType,
            LabelWeight = m.LabelWeight,
            CoreWeight = m.CoreWeight,
            NozzleTempMin = m.NozzleTempMin,
            NozzleTempMax = m.NozzleTempMax
        };

        private static Dictionary<string, JObject> ToIdMap(JArray? items)
        {
            var map = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            if (items == null) return map;

            foreach (var token in items)
            {
                if (token is JObject obj && obj["id"] != null)
                    map[obj["id"]!.ToString()] = obj;
            }

            return map;
        }

        private static (string? rgba, string? extraColors) ParseColorArrayOrString(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return (null, null);

            if (token is JArray arr)
            {
                var hexes = arr.Select(t => NormalizeRgba(t.ToString())).OfType<string>().ToList();
                if (hexes.Count == 0) return (null, null);
                return (hexes[0], hexes.Count > 1 ? string.Join(",", hexes) : null);
            }

            return (NormalizeRgba(token.ToString()), null);
        }

        private static IEnumerable<string> ReadStringList(JToken? token)
        {
            if (token is JArray arr)
            {
                foreach (var item in arr)
                {
                    var s = item.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) yield return s;
                }
            }
            else if (token != null && token.Type == JTokenType.String)
            {
                var s = token.ToString();
                if (!string.IsNullOrWhiteSpace(s)) yield return s;
            }
        }

        private string? CacheFilePath(string fileName) =>
            string.IsNullOrWhiteSpace(CacheDirectory) ? null : Path.Combine(CacheDirectory, fileName);

        private T? LoadJsonFile<T>(string fileName) where T : class
        {
            var path = CacheFilePath(fileName);
            if (path == null || !File.Exists(path)) return null;

            try
            {
                return JsonConvert.DeserializeObject<T>(File.ReadAllText(path));
            }
            catch
            {
                return null;
            }
        }

        private void SaveJsonFile<T>(string fileName, T value)
        {
            var path = CacheFilePath(fileName);
            if (path == null) return;

            try
            {
                Directory.CreateDirectory(CacheDirectory!);
                File.WriteAllText(path, JsonConvert.SerializeObject(value));
            }
            catch
            {
                // Best-effort cache write
            }
        }

        #endregion

        public class OfdIndex
        {
            public Dictionary<string, BarcodeFilamentMatch> ByGtin { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, BarcodeFilamentMatch> ByArticle { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            [JsonIgnore] public List<ExternalFilament> BambuExternalFilaments { get; set; } = [];
        }

        public class CommunityIndex
        {
            public Dictionary<string, BarcodeFilamentMatch> ByGtin { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, BarcodeFilamentMatch> BySku { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            [JsonIgnore] public List<ExternalFilament> BambuExternalFilaments { get; set; } = [];
        }
    }
}
