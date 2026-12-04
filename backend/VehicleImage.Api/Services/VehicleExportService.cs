using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using VehicleImage.Api.Data;
using VehicleImage.Api.Entities;
using VehicleImageEntity = VehicleImage.Api.Entities.VehicleImage;

namespace VehicleImage.Api.Services;

public sealed class VehicleExportService : IVehicleExportService
{
    private static readonly string[] FixedHeaders =
    [
        "Id",
        "Make",
        "Model",
        "Variant",
        "Year",
        "VinOrStockNumber",
        "KmRan",
        "FuelType",
        "Transmission",
        "AskingPrice",
        "Description",
        "PrimaryImageUrl",
        "AllImageUrls",
        "CreatedAtUtc"
    ];

    private readonly ApplicationDbContext _dbContext;

    public VehicleExportService(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<byte[]> ExportVehiclesXlsxAsync(
        VehicleExportFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        IQueryable<Vehicle> query = _dbContext.Vehicles
            .AsNoTracking()
            .Include(v => v.Images);

        if (filter is not null)
        {
            if (!string.IsNullOrWhiteSpace(filter.Make))
            {
                string makeFilter = filter.Make.Trim().ToLower();
                query = query.Where(v => v.Make.ToLower() == makeFilter);
            }

            if (!string.IsNullOrWhiteSpace(filter.FuelType))
            {
                string fuelFilter = filter.FuelType.Trim().ToLower();
                query = query.Where(v => v.FuelType != null && v.FuelType.ToLower() == fuelFilter);
            }

            if (filter.Year.HasValue)
            {
                int yearFilter = filter.Year.Value;
                query = query.Where(v => v.Year == yearFilter);
            }

            if (!string.IsNullOrWhiteSpace(filter.Search))
            {
                string term = filter.Search.Trim().ToLower();
                query = query.Where(v =>
                    v.Make.ToLower().Contains(term) ||
                    v.Model.ToLower().Contains(term) ||
                    (v.Variant != null && v.Variant.ToLower().Contains(term)) ||
                    (v.VinOrStockNumber != null && v.VinOrStockNumber.ToLower().Contains(term)) ||
                    (v.FuelType != null && v.FuelType.ToLower().Contains(term)) ||
                    (v.Transmission != null && v.Transmission.ToLower().Contains(term)) ||
                    (v.Description != null && v.Description.ToLower().Contains(term)));
            }
        }

        List<Vehicle> vehicles = await query
            .OrderByDescending(v => v.CreatedAt)
            .ThenByDescending(v => v.Id)
            .ToListAsync(cancellationToken);

        var parsedMetadata = new List<Dictionary<string, string>>(vehicles.Count);
        var dynamicKeySet = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Vehicle vehicle in vehicles)
        {
            Dictionary<string, string> meta = ParseMetadataDictionary(vehicle.MetadataJson);
            parsedMetadata.Add(meta);
            foreach (string key in meta.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    dynamicKeySet.Add(key);
                }
            }
        }

        List<string> dynamicHeaders = dynamicKeySet.ToList();

        using var workbook = new XLWorkbook();
        IXLWorksheet sheet = workbook.Worksheets.Add("Vehicles");

        // Header row (Row 1)
        for (int c = 0; c < FixedHeaders.Length; c++)
        {
            sheet.Cell(1, c + 1).Value = FixedHeaders[c];
        }

        for (int d = 0; d < dynamicHeaders.Count; d++)
        {
            SetSanitizedTextCell(sheet.Cell(1, FixedHeaders.Length + d + 1), dynamicHeaders[d]);
        }

        sheet.Row(1).Style.Font.Bold = true;

        // Data rows (Row 2+)
        for (int i = 0; i < vehicles.Count; i++)
        {
            Vehicle v = vehicles[i];
            Dictionary<string, string> meta = parsedMetadata[i];
            int rowNum = i + 2;

            List<string> orderedUrls = v.Images
                .OrderByDescending(img => img.IsPrimary)
                .ThenBy(img => img.DisplayOrder)
                .ThenByDescending(img => img.TotalPixels > 0 ? img.TotalPixels : (long)img.Width * img.Height)
                .ThenBy(img => img.CreatedAt)
                .ThenBy(img => img.Id)
                .Select(img => !string.IsNullOrWhiteSpace(img.ExternalUrl)
                    ? img.ExternalUrl
                    : VehicleService.BuildInternalImageUrl(img.Id))
                .ToList();

            string primaryImageUrl = orderedUrls.FirstOrDefault() ?? string.Empty;
            string allImageUrls = string.Join("\n", orderedUrls);

            sheet.Cell(rowNum, 1).Value = v.Id.ToString();
            SetSanitizedTextCell(sheet.Cell(rowNum, 2), v.Make);
            SetSanitizedTextCell(sheet.Cell(rowNum, 3), v.Model);
            SetSanitizedTextCell(sheet.Cell(rowNum, 4), v.Variant);
            sheet.Cell(rowNum, 5).Value = v.Year;
            SetSanitizedTextCell(sheet.Cell(rowNum, 6), v.VinOrStockNumber);

            if (v.KmRan.HasValue)
            {
                sheet.Cell(rowNum, 7).Value = v.KmRan.Value;
            }
            else
            {
                sheet.Cell(rowNum, 7).Value = string.Empty;
            }

            SetSanitizedTextCell(sheet.Cell(rowNum, 8), v.FuelType);
            SetSanitizedTextCell(sheet.Cell(rowNum, 9), v.Transmission);

            if (v.AskingPrice.HasValue)
            {
                sheet.Cell(rowNum, 10).Value = v.AskingPrice.Value;
            }
            else
            {
                sheet.Cell(rowNum, 10).Value = string.Empty;
            }

            SetSanitizedTextCell(sheet.Cell(rowNum, 11), v.Description);
            SetSanitizedTextCell(sheet.Cell(rowNum, 12), primaryImageUrl);

            IXLCell allUrlsCell = sheet.Cell(rowNum, 13);
            SetSanitizedTextCell(allUrlsCell, allImageUrls);
            allUrlsCell.Style.Alignment.WrapText = true;

            sheet.Cell(rowNum, 14).Value = v.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            for (int d = 0; d < dynamicHeaders.Count; d++)
            {
                string key = dynamicHeaders[d];
                string val = meta.TryGetValue(key, out string? found) ? found : string.Empty;
                SetSanitizedTextCell(sheet.Cell(rowNum, FixedHeaders.Length + d + 1), val);
            }
        }

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    private static void SetSanitizedTextCell(IXLCell cell, string? rawValue)
    {
        string sanitized = SanitizeFormulaInjection(rawValue);
        if (sanitized.StartsWith('\''))
        {
            // ClosedXML treats a single leading apostrophe as IncludeQuotePrefix metadata and strips it;
            // prepending an extra apostrophe keeps the literal '-prefixed value intact in GetString().
            cell.Value = "'" + sanitized;
            return;
        }

        cell.Value = sanitized;
    }

    public static string SanitizeFormulaInjection(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            return "'" + value;
        }

        string trimmedStart = value.TrimStart();
        if (trimmedStart.Length > 0 && trimmedStart[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            return "'" + value;
        }

        return value;
    }

    private static Dictionary<string, string> ParseMetadataDictionary(string? metadataJson)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                string val = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.ToString();
                result[prop.Name] = val;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed metadata JSON rows without crashing export
        }

        return result;
    }
}
