using BambuMan.Shared.Enums;
using BambuMan.Shared.Localization;
using BambuMan.Shared.Models;
using BambuMan.Shared.Nfc;
using BambuMan.Shared.Services;

namespace BambuMan.Shared.Test.Bambuddy
{
    [Trait("Category", "Bambuddy")]
    public class CatalogAndLocalizationTests
    {
        #region Barcode classification & catalogs

        [Theory(DisplayName = "ClassifyCode distinguishes valid GTIN barcodes from SKUs")]
        [InlineData("4006381333931", "4006381333931", "gtin")]
        [InlineData("0012345678905", "12345678905", "gtin")]
        [InlineData("1234567890123", "1234567890123", "sku")] // bad check digit
        [InlineData("PM70112", "PM70112", "sku")]
        public void ClassifyCode_Works(string raw, string expectedCode, string expectedKind)
        {
            var (code, kind) = FilamentCatalogService.ClassifyCode(raw);
            Assert.Equal(expectedCode, code);
            Assert.Equal(expectedKind, kind);
        }

        [Theory(DisplayName = "CanonicalMaterial normalizes nylon and case variants")]
        [InlineData("Nylon", "PA")]
        [InlineData("PA6-CF", "PA-CF")]
        [InlineData("petg", "PETG")]
        [InlineData("PLA+", "PLA+")]
        public void CanonicalMaterial_Works(string input, string expected)
        {
            Assert.Equal(expected, FilamentCatalogService.CanonicalMaterial(input));
        }

        [Fact(DisplayName = "ParseOfdJson indexes GTIN, SKU and Bambu external filaments")]
        public void ParseOfdJson_IndexesEntries()
        {
            const string sampleOfd = """
            {
              "brands": [
                { "id": "b1", "name": "Polymaker" },
                { "id": "b2", "name": "Bambu Lab" }
              ],
              "filaments": [
                { "id": "f1", "brand_id": "b1", "name": "PolyTerra PLA Matte", "material": "PLA", "min_print_temperature": 190, "max_print_temperature": 230 },
                { "id": "f2", "brand_id": "b2", "name": "PLA Matte", "material": "PLA", "min_print_temperature": 190, "max_print_temperature": 230 }
              ],
              "variants": [
                { "id": "v1", "filament_id": "f1", "name": "Charcoal Black", "color_hex": "#222222" },
                { "id": "v2", "filament_id": "f2", "name": "Charcoal", "color_hex": "#000000" }
              ],
              "sizes": [
                { "variant_id": "v1", "gtin": "6970827080015", "article_number": "PM70801", "filament_weight": 1000, "empty_spool_weight": 140 }
              ]
            }
            """;

            var index = FilamentCatalogService.ParseOfdJson(sampleOfd);

            Assert.True(index.ByGtin.TryGetValue("6970827080015", out var byGtin));
            Assert.Equal("Polymaker", byGtin!.Brand);
            Assert.Equal("PLA", byGtin.Material);
            Assert.Equal("Charcoal Black", byGtin.ColorName);
            Assert.Equal("222222FF", byGtin.Rgba);
            Assert.Equal(140, byGtin.CoreWeight);

            Assert.True(index.ByArticle.TryGetValue("PM70801", out var bySku));
            Assert.Equal("Polymaker", bySku!.Brand);

            var bambu = Assert.Single(index.BambuExternalFilaments);
            Assert.Equal("Bambu Lab", bambu.Manufacturer);
            Assert.Equal("Matte Charcoal", bambu.Name);
        }

        [Fact(DisplayName = "ParseSpoolmanCommunityJson indexes EANs and SKUs")]
        public void ParseSpoolmanCommunityJson_IndexesEntries()
        {
            const string sample = """
            [
              {
                "id": "esun_pla_matte_black",
                "manufacturer": "eSUN",
                "name": "Matte Black",
                "material": "PLA",
                "finish": "matte",
                "weight": 1000,
                "spool_weight": 230,
                "color_hex": "111111",
                "extruder_temp_range": [190, 220],
                "eans": ["6922572219225"],
                "codes": ["ESUN-MB-1KG"]
              }
            ]
            """;

            var index = FilamentCatalogService.ParseSpoolmanCommunityJson(sample);

            Assert.True(index.ByGtin.TryGetValue("6922572219225", out var hit));
            Assert.Equal("eSUN", hit!.Brand);
            Assert.Equal("Black", hit.ColorName);
            Assert.Equal("Matte", hit.Subtype);
            Assert.Equal("matte", hit.EffectType);
            Assert.Equal(190, hit.NozzleTempMin);
            Assert.Equal(220, hit.NozzleTempMax);

            Assert.True(index.BySku.ContainsKey("ESUN-MB-1KG"));
        }

        [Fact(DisplayName = "Learned barcode cache persists and resolves offline")]
        public async Task LearnedBarcodeCache_RoundTrips()
        {
            var dir = Path.Combine(Path.GetTempPath(), "bambuman-barcode-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var writer = new FilamentCatalogService { CacheDirectory = dir };
                writer.SaveLearnedBarcode("CUSTOM-SKU-42", new BarcodeFilamentMatch
                {
                    Brand = "Prusament",
                    Material = "PETG",
                    ColorName = "Prusa Orange",
                    Rgba = "EB6D24",
                    LabelWeight = 1000
                });

                var reader = new FilamentCatalogService { CacheDirectory = dir };
                var found = await reader.LookupBarcodeAsync("custom-sku-42", FilamentCatalogSource.SpoolmanDb, TestContext.Current.CancellationToken);

                Assert.NotNull(found);
                Assert.Equal("cache", found!.Source);
                Assert.Equal("Prusament", found.Brand);
                Assert.Equal("PETG", found.Material);
                Assert.Equal("Prusa Orange", found.ColorName);
                Assert.Equal("EB6D24FF", found.Rgba);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        #endregion

        #region OpenSpool NFC

        [Fact(DisplayName = "OpenSpoolTagHelper encodes and decodes NDEF payload")]
        public void OpenSpoolTagHelper_RoundTrips()
        {
            var payload = OpenSpoolTagHelper.CreatePayload("PLA", "#1A2B3CFF", "Polymaker", 195, 220, "Matte", spoolId: 99);
            var tagInfo = OpenSpoolTagHelper.CreateWritableTagInfo(payload);

            Assert.True(OpenSpoolTagHelper.TryParse(tagInfo, out var parsed));
            Assert.NotNull(parsed);
            Assert.Equal("openspool", parsed!.Protocol);
            Assert.Equal("PLA", parsed.Type);
            Assert.Equal("1A2B3C", parsed.ColorHex);
            Assert.Equal("Polymaker", parsed.Brand);
            Assert.Equal("195", parsed.MinTemp);
            Assert.Equal("220", parsed.MaxTemp);
            Assert.Equal("Matte", parsed.Subtype);
            Assert.Equal(99, parsed.SpoolId);
        }

        [Fact(DisplayName = "OpenSpoolTagHelper compact NTAG213 mode drops optional fields and fits within 144 bytes")]
        public void OpenSpoolTagHelper_CompactModeFitsNtag213()
        {
            var full = OpenSpoolTagHelper.CreatePayload("PLA", "00AE42", "Polymaker PolyTerra Super Long Brand Name", 190, 230, "Matte", spoolId: 123, compactForNtag213: false);
            var compact = OpenSpoolTagHelper.CreatePayload("PLA", "00AE42", "Polymaker PolyTerra Super Long Brand Name", 190, 230, "Matte", spoolId: 123, compactForNtag213: true);

            Assert.True(OpenSpoolTagHelper.EstimateNdefBytes(full) > OpenSpoolTagHelper.Ntag213CapacityBytes);
            Assert.True(OpenSpoolTagHelper.FitsNtag213(compact));
            Assert.True(OpenSpoolTagHelper.EstimateNdefBytes(compact) <= OpenSpoolTagHelper.Ntag213CapacityBytes);
            Assert.Null(compact.MinTemp);
            Assert.Null(compact.MaxTemp);
            Assert.Null(compact.Subtype);
            Assert.Null(compact.SpoolId);
        }

        [Fact(DisplayName = "SearchCatalogAsync finds embedded SpoolmanDB entries and ClearCaches resets status")]
        public async Task SearchCatalogAndCacheStatus_Work()
        {
            var dir = Path.Combine(Path.GetTempPath(), "filamentsync-cache-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var service = new FilamentCatalogService { CacheDirectory = dir };
                var results = await service.SearchCatalogAsync("Charcoal", FilamentCatalogSource.SpoolmanDb, limit: 10, TestContext.Current.CancellationToken);

                Assert.NotEmpty(results);
                Assert.Contains(results, r => (r.ColorName ?? string.Empty).Contains("Charcoal", StringComparison.OrdinalIgnoreCase));

                service.SaveLearnedBarcode("TEST-CACHE-1", new BarcodeFilamentMatch { Brand = "eSUN", Material = "PLA", ColorName = "Red" });
                Assert.Equal(1, service.GetCacheStatus().LearnedBarcodeCount);

                service.ClearCaches(includeLearnedBarcodes: true);
                Assert.Equal(0, service.GetCacheStatus().LearnedBarcodeCount);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        #endregion

        #region Localization

        [Theory(DisplayName = "All translation tables contain every English key")]
        [InlineData(AppLanguage.German)]
        [InlineData(AppLanguage.French)]
        [InlineData(AppLanguage.Spanish)]
        public void Localization_AllLanguagesHaveCompleteKeyParity(AppLanguage language)
        {
            var table = L.GetTable(language);
            var missing = L.Keys.Where(k => !table.ContainsKey(k) || string.IsNullOrWhiteSpace(table[k])).ToList();

            Assert.Empty(missing);
        }

        [Fact(DisplayName = "Localization switches languages cleanly and falls back for unknown keys")]
        public void Localization_SwitchesAndFallsBack()
        {
            var previous = L.Current;
            try
            {
                L.Current = AppLanguage.German;
                Assert.Equal("Einstellungen", L.T("settings.title"));

                L.Current = AppLanguage.French;
                Assert.Equal("Paramètres", L.T("settings.title"));

                L.Current = AppLanguage.Spanish;
                Assert.Equal("Ajustes", L.T("settings.title"));

                L.Current = AppLanguage.English;
                Assert.Equal("Settings", L.T("settings.title"));

                Assert.Equal("nonexistent.key", L.T("nonexistent.key"));
            }
            finally
            {
                L.Current = previous;
            }
        }

        #endregion
    }
}
