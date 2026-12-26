namespace BambuMan.Shared.Enums
{
    /// <summary>
    /// Filament metadata database used for NFC enrichment and barcode lookups.
    /// Persisted by name, so declaration order is safe to change.
    /// </summary>
    public enum FilamentCatalogSource
    {
        /// <summary>BambuMan's embedded SpoolmanDB catalog (default, works 100% offline).</summary>
        SpoolmanDb,

        /// <summary>Open Filament Database (https://openfilamentdatabase.org) — best barcode/GTIN coverage.</summary>
        OpenFilamentDatabase,

        /// <summary>SpoolmanDB-Community (community-maintained catalog with broad third-party brand coverage).</summary>
        SpoolmanDbCommunity,

        /// <summary>Combined cross-referenced lookup (OFD + SpoolmanDB-Community + embedded SpoolmanDB fallback).</summary>
        Combined
    }

    public static class FilamentCatalogSourceExtensions
    {
        public static string DisplayName(this FilamentCatalogSource source) => source switch
        {
            FilamentCatalogSource.SpoolmanDb => "SpoolmanDB (Default)",
            FilamentCatalogSource.OpenFilamentDatabase => "Open Filament DB (OFD)",
            FilamentCatalogSource.SpoolmanDbCommunity => "SpoolmanDB-Community",
            FilamentCatalogSource.Combined => "Combined (OFD + SpoolmanDB)",
            _ => source.ToString()
        };
    }
}
