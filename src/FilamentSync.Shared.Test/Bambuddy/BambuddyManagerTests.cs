using Bambuddy.Api.Client;
using Bambuddy.Api.Model;
using BambuMan.Shared.Enums;
using Newtonsoft.Json;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Models;
using System.Text.Json;
using ExternalFilament = SpoolMan.Api.Model.ExternalFilament;
using SystemJsonSerializer = System.Text.Json.JsonSerializer;

namespace BambuMan.Shared.Test.Bambuddy
{
    [Trait("Category", "Bambuddy")]
    public class BambuddyManagerTests
    {
        [Fact(DisplayName = "BuildSpoolCreate maps tag fields and converts price")]
        public void BuildSpoolCreate_MapsFieldsAndConvertsPrice()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.AbsWhite)!;

            var create = BambuddyManager.BuildSpoolCreate(info, matched: null, price: 25m, location: "Shelf A");

            Assert.Equal("ABS", create.Material);
            Assert.Null(create.Subtype); // detailed "ABS" == material -> no subtype
            Assert.Equal("GFB00", create.SlicerFilament); // tray_info_idx = "G" + FB00
            Assert.Equal("Bambu ABS", create.SlicerFilamentName);
            Assert.Equal("FFFFFFFF", create.Rgba);
            Assert.Equal("FFFFFFFF", create.ColorName);
            Assert.Equal("Bambu Lab", create.Brand);
            Assert.Equal(1000, create.LabelWeight);
            Assert.Equal(250, create.CoreWeight);
            Assert.Equal(240, create.NozzleTempMin);
            Assert.Equal(270, create.NozzleTempMax);
            Assert.Equal("Shelf A", create.StorageLocation);
            Assert.Equal("nfc_scan", create.DataOrigin);
            Assert.Equal("bambu_rfid", create.TagType);
            Assert.Equal(25m, create.CostPerKg); // 25 / (1000 / 1000)
        }

        [Fact(DisplayName = "BuildSpoolCreate omits blank storage_location and trims whitespace")]
        public void BuildSpoolCreate_TrimsOrOmitsStorageLocation()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.AbsWhite)!;
            var options = new JsonSerializerOptions();
            options.Converters.Add(new SpoolCreateJsonConverter());

            var blank = BambuddyManager.BuildSpoolCreate(info, matched: null, price: null, location: "   ");
            var blankJson = SystemJsonSerializer.Serialize(blank, options);
            Assert.DoesNotContain("storage_location", blankJson);

            var trimmed = BambuddyManager.BuildSpoolCreate(info, matched: null, price: null, location: "  Lager  ");
            var trimmedJson = SystemJsonSerializer.Serialize(trimmed, options);
            Assert.Equal("Lager", trimmed.StorageLocation);
            Assert.Contains("\"storage_location\":\"Lager\"", trimmedJson);
        }

        [Fact(DisplayName = "BuildSpoolCreate strips the material prefix off the subtype and maps the slicer preset")]
        public void BuildSpoolCreate_StripsSubtypePrefixAndMapsSlicerPreset()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.PlaWood)!;

            var create = BambuddyManager.BuildSpoolCreate(info, matched: null, price: null, location: null);

            Assert.Equal("PLA", create.Material);
            Assert.Equal("Wood", create.Subtype); // "PLA Wood" -> "Wood"
            Assert.Equal("GFA16", create.SlicerFilament); // tray_info_idx = "G" + FA16 (Bambu PLA Wood)
            Assert.Equal("Bambu PLA Wood", create.SlicerFilamentName);
        }

        [Fact(DisplayName = "BuildSpoolCreate normalizes an Aero variant to the base material with no subtype")]
        public void BuildSpoolCreate_NormalizesAeroToBaseMaterial()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.AsaAero)!;

            var create = BambuddyManager.BuildSpoolCreate(info, matched: null, price: null, location: null);

            Assert.Equal("ASA", create.Material); // "ASA Aero" -> base "ASA"
            Assert.Null(create.Subtype);          // Aero finish lives in the slicer preset, not the subtype
            Assert.Equal("GFB02", create.SlicerFilament); // Bambu ASA-Aero
        }

        [Fact(DisplayName = "BuildSpoolCreate converts price by label weight")]
        public void BuildSpoolCreate_ConvertsPriceByLabelWeight()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.AbsWhite)!;
            info.SpoolWeight = 500;

            var create = BambuddyManager.BuildSpoolCreate(info, matched: null, price: 20m, location: null);

            Assert.Equal(500, create.LabelWeight);
            Assert.Equal(40m, create.CostPerKg); // 20 / (500 / 1000)
        }

        [Theory(DisplayName = "NormalizeBrand maps Bambu variants and empty values to Bambu Lab")]
        [InlineData(null, "Bambu Lab")]
        [InlineData("", "Bambu Lab")]
        [InlineData("Bambu", "Bambu Lab")]
        [InlineData("bambu", "Bambu Lab")]
        [InlineData("BambuLab", "Bambu Lab")]
        [InlineData("Bambu Lab", "Bambu Lab")]
        [InlineData(" bambu lab ", "Bambu Lab")]
        [InlineData("Polymaker", "Polymaker")]
        public void NormalizeBrand_MapsBambuVariants(string? input, string expected)
        {
            Assert.Equal(expected, BambuddyManager.NormalizeBrand(input));
        }

        [Fact(DisplayName = "BuildSpoolCreate normalizes matched Bambu manufacturer to Bambu Lab")]
        public void BuildSpoolCreate_NormalizesMatchedBambuBrand()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.AbsWhite)!;
            var matched = new ExternalFilament("bambu_abs_white", "Bambu", "White", "ABS", 1.05m, 1000m, 1.75m);

            var create = BambuddyManager.BuildSpoolCreate(info, matched, price: null, location: null);

            Assert.Equal("Bambu Lab", create.Brand);
            Assert.Equal("White", create.ColorName);
        }

        private static string SerializeLinkTag(LinkTagRequest request)
        {
            var options = new JsonSerializerOptions();
            options.Converters.Add(new LinkTagRequestJsonConverter());
            return SystemJsonSerializer.Serialize(request, options);
        }

        [Fact(DisplayName = "BuildLinkTagRequest sends only 32-char uppercase tray_uuid by default")]
        public void BuildLinkTagRequest_DefaultSendsTrayUuidOnly()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.PlaWood)!;
            info.TrayUid = info.TrayUid!.ToLowerInvariant();

            var request = BambuddyManager.BuildLinkTagRequest(info);
            var json = SerializeLinkTag(request);

            Assert.Null(request.TagUid);
            Assert.Equal("4663E9ADF9CC454380EB58CE627BFE72", request.TrayUuid);
            Assert.Equal("bambu_rfid", request.TagType);
            Assert.Equal("nfc_scan", request.DataOrigin);
            Assert.DoesNotContain("tag_uid", json);
            Assert.Contains("\"tray_uuid\":\"4663E9ADF9CC454380EB58CE627BFE72\"", json);
        }

        [Fact(DisplayName = "BuildLinkTagRequest sends 8-char uppercase tag_uid in legacy mode")]
        public void BuildLinkTagRequest_LegacyModeSendsTagUidOnly()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.PlaWood)!;
            info.SerialNumber = "5b1449f6";

            var request = BambuddyManager.BuildLinkTagRequest(info, BambuddyTagIdMode.TagUid);
            var json = SerializeLinkTag(request);

            Assert.Equal("5B1449F6", request.TagUid);
            Assert.Null(request.TrayUuid);
            Assert.Equal("bambu_rfid", request.TagType);
            Assert.Equal("nfc_scan", request.DataOrigin);
            Assert.Contains("\"tag_uid\":\"5B1449F6\"", json);
            Assert.DoesNotContain("tray_uuid", json);
        }

        [Fact(DisplayName = "BuildLinkTagRequest falls back to tag_uid when tray_uuid is missing")]
        public void BuildLinkTagRequest_FallsBackWhenTrayUuidMissing()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.PlaWood)!;
            info.TrayUid = null;

            var request = BambuddyManager.BuildLinkTagRequest(info, BambuddyTagIdMode.TrayUuid);
            var json = SerializeLinkTag(request);

            Assert.Equal("5B1449F6", request.TagUid);
            Assert.Null(request.TrayUuid);
            Assert.Contains("\"tag_uid\":\"5B1449F6\"", json);
            Assert.DoesNotContain("tray_uuid", json);
        }

        [Fact(DisplayName = "BambuddyManager defaults to TrayUuid mode")]
        public void BambuddyManager_DefaultsToTrayUuidMode()
        {
            var manager = new BambuddyManager(null);

            Assert.Equal(BambuddyTagIdMode.TrayUuid, manager.TagIdMode);
        }

        [Fact(DisplayName = "FindSpoolByTag matches opposite spool side by tray_uuid")]
        public void FindSpoolByTag_MatchesOppositeSideByTrayUuid()
        {
            var manager = new BambuddyManager(null)
            {
                CachedSpools = [Spool(42, trayUuid: "4663E9ADF9CC454380EB58CE627BFE72", tagUid: null)]
            };

            // Side B of the same spool has a different MIFARE hardware UID, but the same 32-char tray_uuid.
            var match = manager.FindSpoolByTag("4663E9ADF9CC454380EB58CE627BFE72", "DEADBEEF");

            Assert.NotNull(match);
            Assert.Equal(42, match!.Id);
        }

        [Theory(DisplayName = "NormalizeColorName strips redundant subtype prefixes")]
        [InlineData("Matte Charcoal", "Matte", "Charcoal")]
        [InlineData("Matte Ivory White", "Matte", "Ivory White")]
        [InlineData("Silk+ Gold", "Silk+", "Gold")]
        [InlineData("Silk+ Gold", "Silk", "Gold")]
        [InlineData("Basic Black", "Basic", "Black")]
        [InlineData("HF Red", "HF", "Red")]
        [InlineData("Charcoal", "Matte", "Charcoal")]
        [InlineData("Matte", "Matte", "Matte")]
        public void NormalizeColorName_StripsSubtypePrefix(string input, string subtype, string expected)
        {
            Assert.Equal(expected, BambuddyManager.NormalizeColorName(input, subtype));
        }

        [Theory(DisplayName = "DeriveEffectType maps Bambu subtypes to Bambuddy effect types")]
        [InlineData("Matte", "matte")]
        [InlineData("Silk+", "silk")]
        [InlineData("Dual Color", "dual-color")]
        [InlineData("Wood", "wood")]
        [InlineData("Basic", null)]
        [InlineData(null, null)]
        public void DeriveEffectType_MapsKnownSubtypes(string? subtype, string? expected)
        {
            Assert.Equal(expected, BambuddyManager.DeriveEffectType(subtype));
        }

        [Fact(DisplayName = "ResolveBambuddyColor matches sub-brand and handles transparent Clear")]
        public void ResolveBambuddyColor_MatchesSubBrandAndClear()
        {
            var catalog = new List<ColorEntryResponse>
            {
                new(1, "Bambu Lab", "Jade White", "#FFFFFF", true, "PLA Basic"),
                new(2, "Bambu Lab", "Ivory White", "#FFFFFF", true, "PLA Matte", effectType: new Option<string?>("matte"))
            };

            var matte = BambuddyManager.ResolveBambuddyColor(catalog, "FFFFFFFF", "PLA Matte");
            Assert.NotNull(matte);
            Assert.Equal("Ivory White", matte!.Value.ColorName);
            Assert.Equal("matte", matte.Value.EffectType);

            var basic = BambuddyManager.ResolveBambuddyColor(catalog, "FFFFFFFF", "PLA Basic");
            Assert.NotNull(basic);
            Assert.Equal("Jade White", basic!.Value.ColorName);

            var clear = BambuddyManager.ResolveBambuddyColor(catalog, "00000000", "PETG Translucent");
            Assert.NotNull(clear);
            Assert.Equal("Clear", clear!.Value.ColorName);
        }

        [Fact(DisplayName = "BuildSpoolCreate strips subtype from matched color name and sets effect_type")]
        public void BuildSpoolCreate_NormalizesColorNameAndSetsEffect()
        {
            var info = JsonConvert.DeserializeObject<BambuFilamentInfo>(SampleTags.PlaWood)!;
            info.DetailedFilamentType = "PLA Matte";
            var matched = new ExternalFilament("bambu_pla_matte_charcoal", "Bambu", "Matte Charcoal", "PLA", 1.24m, 1000m, 1.75m);

            var create = BambuddyManager.BuildSpoolCreate(info, matched, price: null, location: null);

            Assert.Equal("Bambu Lab", create.Brand);
            Assert.Equal("Matte", create.Subtype);
            Assert.Equal("Charcoal", create.ColorName);
            Assert.Equal("matte", create.EffectType);
        }

        [Fact(DisplayName = "BuildSpoolCreateFromBarcode preserves third-party brand and converts price")]
        public void BuildSpoolCreateFromBarcode_MapsThirdPartySpool()
        {
            var match = new BarcodeFilamentMatch
            {
                Brand = "Polymaker",
                Material = "Nylon",
                Subtype = "Matte",
                ColorName = "Matte Army Beige",
                Rgba = "C3B091",
                LabelWeight = 500,
                CoreWeight = 180,
                NozzleTempMin = 250,
                NozzleTempMax = 270
            };

            var create = BambuddyManager.BuildSpoolCreateFromBarcode(match, price: 25m, location: "Drybox 1", note: "Box scan");

            Assert.Equal("Polymaker", create.Brand);
            Assert.Equal("PA", create.Material);
            Assert.Equal("Matte", create.Subtype);
            Assert.Equal("Army Beige", create.ColorName);
            Assert.Equal("C3B091FF", create.Rgba);
            Assert.Equal("matte", create.EffectType);
            Assert.Equal(500, create.LabelWeight);
            Assert.Equal(180, create.CoreWeight);
            Assert.Equal(50m, create.CostPerKg);
            Assert.Equal("barcode_scan", create.DataOrigin);
            Assert.Equal("Drybox 1", create.StorageLocation);
            Assert.Equal("Box scan", create.Note);
        }

        [Fact(DisplayName = "FindSpoolByTag matches tray_uuid case-insensitively")]
        public void FindSpoolByTag_MatchesTrayUuid()
        {
            var manager = new BambuddyManager(null)
            {
                CachedSpools =
                [
                    Spool(1, trayUuid: "ABCDEF0123456789ABCDEF0123456789"),
                    Spool(2, trayUuid: "11112222333344445555666677778888")
                ]
            };

            var match = manager.FindSpoolByTag("abcdef0123456789abcdef0123456789", null);

            Assert.NotNull(match);
            Assert.Equal(1, match!.Id);
        }

        [Fact(DisplayName = "FindSpoolByTag falls back to tag_uid when tray_uuid misses")]
        public void FindSpoolByTag_FallsBackToTagUid()
        {
            var manager = new BambuddyManager(null)
            {
                CachedSpools = [Spool(7, trayUuid: "DEADBEEF", tagUid: "A1B2C3D4")]
            };

            // tray_uuid miss -> tag_uid hit (case-insensitive)
            var byTag = manager.FindSpoolByTag("NOMATCH", "a1b2c3d4");
            Assert.NotNull(byTag);
            Assert.Equal(7, byTag!.Id);

            // neither matches
            Assert.Null(manager.FindSpoolByTag("NOMATCH", "NOPE"));
        }

        private static SpoolResponse Spool(int id, string? trayUuid = null, string? tagUid = null) =>
            new("PLA", id, DateTime.MinValue, DateTime.MinValue,
                trayUuid: new Option<string?>(trayUuid),
                tagUid: new Option<string?>(tagUid));
    }
}
