using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public sealed partial class VehicleRowGrouperService : IVehicleRowGrouperService
{
    private const string StatusReady = "Ready";
    private const string StatusNeedsAttention = "NeedsAttention";

    public List<MappedVehicleCandidate> GroupRows(CleanedWorkbookDto workbook, ColumnMappingResult mapping)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(mapping);

        var accumulators = new List<VehicleAccumulator>();
        var byKey = new Dictionary<string, VehicleAccumulator>(StringComparer.OrdinalIgnoreCase);

        IdentityTuple? lastIdentity = null;

        for (int rowIdx = 0; rowIdx < workbook.AllCleanedRows.Count; rowIdx++)
        {
            Dictionary<string, string> row = workbook.AllCleanedRows[rowIdx];

            List<string> rowImageUrls = ExtractRowImageUrls(row, mapping.ImageUrlColumns);

            string? rawMake = GetMappedValue(row, mapping.Make);
            string? rawModel = GetMappedValue(row, mapping.Model);
            string? rawVariant = GetMappedValue(row, mapping.Variant);
            string? rawYear = GetMappedValue(row, mapping.Year);
            string? rawVin = GetMappedValue(row, mapping.VinOrStockNumber);

            bool allIdentityBlank =
                string.IsNullOrWhiteSpace(rawMake) &&
                string.IsNullOrWhiteSpace(rawModel) &&
                string.IsNullOrWhiteSpace(rawVariant) &&
                string.IsNullOrWhiteSpace(rawYear) &&
                string.IsNullOrWhiteSpace(rawVin);

            IdentityTuple resolvedIdentity;
            if (allIdentityBlank && rowImageUrls.Count > 0 && lastIdentity is not null)
            {
                resolvedIdentity = lastIdentity;
            }
            else
            {
                resolvedIdentity = new IdentityTuple(
                    rawMake,
                    rawModel,
                    rawVariant,
                    rawYear,
                    rawVin);
                lastIdentity = resolvedIdentity;
            }

            string groupingKey = BuildGroupingKey(resolvedIdentity, rowIdx);

            if (!byKey.TryGetValue(groupingKey, out VehicleAccumulator? acc))
            {
                acc = new VehicleAccumulator(
                    resolvedIdentity.Make,
                    resolvedIdentity.Model,
                    resolvedIdentity.Variant,
                    resolvedIdentity.Year,
                    resolvedIdentity.VinOrStockNumber,
                    workbook.SourceName);
                byKey[groupingKey] = acc;
                accumulators.Add(acc);
            }
            else
            {
                acc.MergeIdentityIfEmpty(resolvedIdentity);
            }

            acc.AddImageUrls(rowImageUrls);

            acc.MergeScalarsIfEmpty(
                GetMappedValue(row, mapping.KmRan),
                GetMappedValue(row, mapping.FuelType),
                GetMappedValue(row, mapping.Transmission),
                GetMappedValue(row, mapping.AskingPrice),
                GetMappedValue(row, mapping.Description));

            foreach (string unmappedHeader in mapping.UnmappedHeaders)
            {
                if (row.TryGetValue(unmappedHeader, out string? unmappedValue) &&
                    !string.IsNullOrWhiteSpace(unmappedValue))
                {
                    if (!acc.Metadata.TryGetValue(unmappedHeader, out string? existing) ||
                        string.IsNullOrWhiteSpace(existing))
                    {
                        acc.Metadata[unmappedHeader] = unmappedValue.Trim();
                    }
                }
            }
        }

        int maxValidYear = DateTime.UtcNow.Year + 1;
        return accumulators.Select(acc => acc.ToCandidate(maxValidYear)).ToList();
    }

    public static List<string> ExtractRowImageUrls(
        IReadOnlyDictionary<string, string> row,
        IReadOnlyList<string>? imageUrlColumns)
    {
        if (imageUrlColumns is null || imageUrlColumns.Count == 0)
        {
            return [];
        }

        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (string column in imageUrlColumns)
        {
            if (!row.TryGetValue(column, out string? cellValue) || string.IsNullOrWhiteSpace(cellValue))
            {
                continue;
            }

            foreach (string token in SplitMultiUrlCell(cellValue))
            {
                if (seen.Add(token))
                {
                    urls.Add(token);
                }
            }
        }

        return urls;
    }

    public static List<string> SplitMultiUrlCell(string? cellValue)
    {
        if (string.IsNullOrWhiteSpace(cellValue))
        {
            return [];
        }

        string trimmed = cellValue.Trim();
        string[] parts = MultiUrlDelimiterRegex().Split(trimmed);

        var results = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            string candidate = part.Trim();
            if (!string.IsNullOrEmpty(candidate))
            {
                results.Add(candidate);
            }
        }

        return results;
    }

    public static int? ParseYear(string? rawYear)
    {
        if (string.IsNullOrWhiteSpace(rawYear))
        {
            return null;
        }

        string trimmed = rawYear.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intYear))
        {
            return intYear;
        }

        if (decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal decYear) &&
            decYear == decimal.Truncate(decYear) &&
            decYear >= int.MinValue &&
            decYear <= int.MaxValue)
        {
            return (int)decYear;
        }

        return null;
    }

    public static int? ParseKmRan(string? rawKm)
    {
        if (string.IsNullOrWhiteSpace(rawKm))
        {
            return null;
        }

        string cleaned = KmSuffixRegex().Replace(rawKm, string.Empty)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        if (int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intKm))
        {
            return intKm >= 0 ? intKm : null;
        }

        if (decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal decKm) &&
            decKm >= 0 &&
            decKm <= int.MaxValue)
        {
            return (int)Math.Round(decKm, MidpointRounding.AwayFromZero);
        }

        return null;
    }

    public static decimal? ParseAskingPrice(string? rawPrice)
    {
        if (string.IsNullOrWhiteSpace(rawPrice))
        {
            return null;
        }

        string cleaned = CurrencyPrefixRegex().Replace(rawPrice, string.Empty)
            .Replace("/-", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        if (decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal price))
        {
            return price >= 0 ? price : null;
        }

        return null;
    }

    private static string? GetMappedValue(IReadOnlyDictionary<string, string> row, string? headerName)
    {
        if (string.IsNullOrWhiteSpace(headerName))
        {
            return null;
        }

        if (row.TryGetValue(headerName, out string? value) && !string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        return null;
    }

    private static string BuildGroupingKey(IdentityTuple id, int rowIndex)
    {
        if (!string.IsNullOrWhiteSpace(id.VinOrStockNumber))
        {
            return $"VIN:{id.VinOrStockNumber.Trim().ToUpperInvariant()}";
        }

        bool anyComposite =
            !string.IsNullOrWhiteSpace(id.Make) ||
            !string.IsNullOrWhiteSpace(id.Model) ||
            !string.IsNullOrWhiteSpace(id.Variant) ||
            !string.IsNullOrWhiteSpace(id.Year);

        if (!anyComposite)
        {
            return $"ROW:{rowIndex}";
        }

        string makeKey = (id.Make ?? string.Empty).Trim().ToUpperInvariant();
        string modelKey = (id.Model ?? string.Empty).Trim().ToUpperInvariant();
        string variantKey = (id.Variant ?? string.Empty).Trim().ToUpperInvariant();
        string yearKey = ParseYear(id.Year)?.ToString(CultureInfo.InvariantCulture)
            ?? (id.Year ?? string.Empty).Trim().ToUpperInvariant();

        return $"COMP:{makeKey}\u001F{modelKey}\u001F{variantKey}\u001F{yearKey}";
    }

    [GeneratedRegex(@"(?:\s*[,;|\r\n]+)+\s*(?=https?://)", RegexOptions.IgnoreCase)]
    private static partial Regex MultiUrlDelimiterRegex();

    [GeneratedRegex(@"\b(?:kms?|kilometers?)\b\.?", RegexOptions.IgnoreCase)]
    private static partial Regex KmSuffixRegex();

    [GeneratedRegex(@"(?:₹|\$|€|£|\bINR\b|\bRs\.?|\bUSD\b|\bEUR\b)", RegexOptions.IgnoreCase)]
    private static partial Regex CurrencyPrefixRegex();

    private sealed record IdentityTuple(
        string? Make,
        string? Model,
        string? Variant,
        string? Year,
        string? VinOrStockNumber
    );

    private sealed class VehicleAccumulator
    {
        private readonly string _sourceWorkbook;
        private readonly List<string> _imageUrls = [];
        private readonly HashSet<string> _seenUrls = new(StringComparer.Ordinal);

        public string? Make { get; private set; }
        public string? Model { get; private set; }
        public string? Variant { get; private set; }
        public string? RawYear { get; private set; }
        public string? VinOrStockNumber { get; private set; }
        public string? RawKmRan { get; private set; }
        public string? FuelType { get; private set; }
        public string? Transmission { get; private set; }
        public string? RawAskingPrice { get; private set; }
        public string? Description { get; private set; }
        public Dictionary<string, string> Metadata { get; } = new(StringComparer.Ordinal);

        public VehicleAccumulator(
            string? make,
            string? model,
            string? variant,
            string? rawYear,
            string? vinOrStockNumber,
            string sourceWorkbook)
        {
            Make = make;
            Model = model;
            Variant = variant;
            RawYear = rawYear;
            VinOrStockNumber = vinOrStockNumber;
            _sourceWorkbook = sourceWorkbook;
        }

        public void MergeIdentityIfEmpty(IdentityTuple id)
        {
            if (string.IsNullOrWhiteSpace(Make) && !string.IsNullOrWhiteSpace(id.Make))
            {
                Make = id.Make;
            }
            if (string.IsNullOrWhiteSpace(Model) && !string.IsNullOrWhiteSpace(id.Model))
            {
                Model = id.Model;
            }
            if (string.IsNullOrWhiteSpace(Variant) && !string.IsNullOrWhiteSpace(id.Variant))
            {
                Variant = id.Variant;
            }
            if (string.IsNullOrWhiteSpace(RawYear) && !string.IsNullOrWhiteSpace(id.Year))
            {
                RawYear = id.Year;
            }
            if (string.IsNullOrWhiteSpace(VinOrStockNumber) && !string.IsNullOrWhiteSpace(id.VinOrStockNumber))
            {
                VinOrStockNumber = id.VinOrStockNumber;
            }
        }

        public void AddImageUrls(IReadOnlyList<string> urls)
        {
            foreach (string url in urls)
            {
                if (_seenUrls.Add(url))
                {
                    _imageUrls.Add(url);
                }
            }
        }

        public void MergeScalarsIfEmpty(
            string? kmRan,
            string? fuelType,
            string? transmission,
            string? askingPrice,
            string? description)
        {
            if (string.IsNullOrWhiteSpace(RawKmRan) && !string.IsNullOrWhiteSpace(kmRan))
            {
                RawKmRan = kmRan;
            }
            if (string.IsNullOrWhiteSpace(FuelType) && !string.IsNullOrWhiteSpace(fuelType))
            {
                FuelType = fuelType;
            }
            if (string.IsNullOrWhiteSpace(Transmission) && !string.IsNullOrWhiteSpace(transmission))
            {
                Transmission = transmission;
            }
            if (string.IsNullOrWhiteSpace(RawAskingPrice) && !string.IsNullOrWhiteSpace(askingPrice))
            {
                RawAskingPrice = askingPrice;
            }
            if (string.IsNullOrWhiteSpace(Description) && !string.IsNullOrWhiteSpace(description))
            {
                Description = description;
            }
        }

        public MappedVehicleCandidate ToCandidate(int maxValidYear)
        {
            int? parsedYear = ParseYear(RawYear);
            int? parsedKm = ParseKmRan(RawKmRan);
            decimal? parsedPrice = ParseAskingPrice(RawAskingPrice);

            var missingFields = new List<string>(4);
            if (string.IsNullOrWhiteSpace(Make))
            {
                missingFields.Add("Make");
            }
            if (string.IsNullOrWhiteSpace(Model))
            {
                missingFields.Add("Model");
            }
            if (string.IsNullOrWhiteSpace(Variant))
            {
                missingFields.Add("Variant");
            }
            if (!parsedYear.HasValue || parsedYear.Value < 1900 || parsedYear.Value > maxValidYear)
            {
                missingFields.Add("Year");
            }

            string validationStatus = missingFields.Count == 0 ? StatusReady : StatusNeedsAttention;
            string metadataJson = JsonSerializer.Serialize(Metadata);

            return new MappedVehicleCandidate(
                Make: Make,
                Model: Model,
                Variant: Variant,
                Year: parsedYear,
                VinOrStockNumber: VinOrStockNumber,
                KmRan: parsedKm,
                FuelType: FuelType,
                Transmission: Transmission,
                AskingPrice: parsedPrice,
                Description: Description,
                ImageUrls: _imageUrls,
                Metadata: Metadata,
                MetadataJson: metadataJson,
                ValidationStatus: validationStatus,
                MissingFields: missingFields,
                SourceWorkbook: _sourceWorkbook);
        }
    }
}
