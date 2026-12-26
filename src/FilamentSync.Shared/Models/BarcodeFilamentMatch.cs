namespace BambuMan.Shared.Models
{
    /// <summary>
    /// Filament metadata returned from a barcode/SKU lookup (OFD, SpoolmanDB-Community, or local cache)
    /// or entered manually for third-party / boxed spools without a Bambu RFID tag.
    /// </summary>
    public class BarcodeFilamentMatch
    {
        public string? Code { get; set; }
        public string? CodeKind { get; set; }
        public string? Source { get; set; }
        public string Brand { get; set; } = string.Empty;
        public string Material { get; set; } = "PLA";
        public string? Subtype { get; set; }
        public string? ColorName { get; set; }
        public string? Rgba { get; set; }
        public string? ExtraColors { get; set; }
        public string? EffectType { get; set; }
        public int LabelWeight { get; set; } = 1000;
        public int? CoreWeight { get; set; }
        public int? NozzleTempMin { get; set; }
        public int? NozzleTempMax { get; set; }
    }
}
