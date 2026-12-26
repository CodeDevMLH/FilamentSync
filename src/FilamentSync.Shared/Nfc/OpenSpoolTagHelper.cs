using Newtonsoft.Json;
using System.Text;

namespace BambuMan.Shared.Nfc
{
    /// <summary>
    /// Standard OpenSpool NDEF JSON payload written to NTAG213/215/216 tags for third-party spools.
    /// </summary>
    public record OpenSpoolPayload(
        [property: JsonProperty("protocol")] string Protocol,
        [property: JsonProperty("version")] string Version,
        [property: JsonProperty("type")] string Type,
        [property: JsonProperty("color_hex")] string ColorHex,
        [property: JsonProperty("brand")] string Brand,
        [property: JsonProperty("min_temp", NullValueHandling = NullValueHandling.Ignore)] string? MinTemp = null,
        [property: JsonProperty("max_temp", NullValueHandling = NullValueHandling.Ignore)] string? MaxTemp = null,
        [property: JsonProperty("subtype", NullValueHandling = NullValueHandling.Ignore)] string? Subtype = null,
        [property: JsonProperty("spool_id", NullValueHandling = NullValueHandling.Ignore)] int? SpoolId = null);

    /// <summary>
    /// Encodes and decodes OpenSpool JSON NDEF records for writable NFC tags (NTAG213 compact, NTAG215, NTAG216).
    /// Note: Bambu Lab's AMS verifies RSA signatures on official MIFARE Classic tags and cannot
    /// read custom NTAG tags natively; instead, custom tags identify third-party spools for
    /// Bambuddy / SpoolBuddy / FilamentSync to assign to an AMS slot via MQTT.
    /// </summary>
    public static class OpenSpoolTagHelper
    {
        public const string ProtocolName = "openspool";
        public const string ProtocolVersion = "1.0";
        public const string MimeType = "application/json";

        /// <summary>Usable user memory sizes of common NTAG chips (bytes).</summary>
        public const int Ntag213CapacityBytes = 144;
        public const int Ntag215CapacityBytes = 504;
        public const int Ntag216CapacityBytes = 888;

        /// <summary>
        /// NDEF framing overhead for a single short-record MIME record (<c>application/json</c> = 16 bytes)
        /// plus NDEF TLV wrapper (2 bytes header + 1 byte terminator) + record header (3 bytes) = 22 bytes.
        /// </summary>
        private const int NdefOverheadBytes = 22;

        public static OpenSpoolPayload CreatePayload(
            string material,
            string? colorHexOrRgba,
            string? brand,
            int? minTemp = null,
            int? maxTemp = null,
            string? subtype = null,
            int? spoolId = null,
            bool compactForNtag213 = false)
        {
            var hex = (colorHexOrRgba ?? "FFFFFF").Trim().TrimStart('#').ToUpperInvariant();
            if (hex.Length >= 6) hex = hex[..6];
            if (hex.Length != 6 || !hex.All(Uri.IsHexDigit)) hex = "FFFFFF";

            var cleanMaterial = string.IsNullOrWhiteSpace(material) ? "PLA" : material.Trim();
            var cleanBrand = string.IsNullOrWhiteSpace(brand) ? "Generic" : brand.Trim();

            if (compactForNtag213)
            {
                // Drop optional fields first, and truncate overly long brand names if needed so total NDEF fits in 144 B.
                var compact = new OpenSpoolPayload(
                    Protocol: ProtocolName,
                    Version: ProtocolVersion,
                    Type: cleanMaterial.Length > 16 ? cleanMaterial[..16] : cleanMaterial,
                    ColorHex: hex,
                    Brand: cleanBrand);

                if (EstimateNdefBytes(compact) > Ntag213CapacityBytes && cleanBrand.Length > 12)
                {
                    var excess = EstimateNdefBytes(compact) - Ntag213CapacityBytes;
                    var maxLen = Math.Max(4, cleanBrand.Length - excess);
                    compact = compact with { Brand = cleanBrand[..maxLen].TrimEnd() };
                }

                return compact;
            }

            return new OpenSpoolPayload(
                Protocol: ProtocolName,
                Version: ProtocolVersion,
                Type: cleanMaterial,
                ColorHex: hex,
                Brand: cleanBrand,
                MinTemp: minTemp?.ToString(),
                MaxTemp: maxTemp?.ToString(),
                Subtype: string.IsNullOrWhiteSpace(subtype) ? null : subtype.Trim(),
                SpoolId: spoolId);
        }

        public static string SerializeJson(OpenSpoolPayload payload) =>
            JsonConvert.SerializeObject(payload, Formatting.None);

        /// <summary>Total bytes required on the NFC tag (JSON UTF-8 bytes + NDEF MIME framing).</summary>
        public static int EstimateNdefBytes(OpenSpoolPayload payload)
        {
            var jsonBytes = Encoding.UTF8.GetByteCount(SerializeJson(payload));
            // Long-record header adds 3 extra bytes when payload >= 256 bytes.
            var extra = jsonBytes >= 256 ? 3 : 0;
            return jsonBytes + NdefOverheadBytes + extra;
        }

        public static bool FitsNtag213(OpenSpoolPayload payload) => EstimateNdefBytes(payload) <= Ntag213CapacityBytes;

        public static NfcNdefRecord CreateNdefRecord(OpenSpoolPayload payload)
        {
            var json = SerializeJson(payload);
            return new NfcNdefRecord
            {
                TypeFormat = NfcNdefTypeFormat.Mime,
                MimeType = MimeType,
                Payload = Encoding.UTF8.GetBytes(json)
            };
        }

        public static TagInfo CreateWritableTagInfo(OpenSpoolPayload payload) => new([], isNdef: true)
        {
            IsWritable = true,
            Records = [CreateNdefRecord(payload)]
        };

        public static bool TryParse(ITagInfo? tagInfo, out OpenSpoolPayload? payload)
        {
            payload = null;
            if (tagInfo?.Records == null) return false;

            foreach (var record in tagInfo.Records)
            {
                if (record?.Payload == null || record.Payload.Length == 0) continue;

                var text = Encoding.UTF8.GetString(record.Payload).Trim();
                if (!text.StartsWith('{') || !text.Contains("openspool", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    var parsed = JsonConvert.DeserializeObject<OpenSpoolPayload>(text);
                    if (parsed != null && string.Equals(parsed.Protocol, ProtocolName, StringComparison.OrdinalIgnoreCase))
                    {
                        payload = parsed;
                        return true;
                    }
                }
                catch (JsonException)
                {
                    // Not valid OpenSpool JSON
                }
            }

            return false;
        }
    }
}
