using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Models;
using VehicleImage.Api.Security;

namespace VehicleImage.Api.Services;

public sealed partial class WorkbookCleanerService : IWorkbookCleanerService
{
    private static readonly HashSet<string> SentinelNullValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "NULL",
        "N/A",
        "NA",
        "-",
        "--",
        "none"
    };

    private static readonly char[] InvisibleChars = ['\u200B', '\u200C', '\u200D', '\uFEFF'];

    private readonly IOpenXmlArchiveValidator _archiveValidator;
    private readonly WorkbookCleaningOptions _options;
    private readonly ILogger<WorkbookCleanerService> _logger;

    public WorkbookCleanerService(
        IOpenXmlArchiveValidator archiveValidator,
        IOptions<WorkbookCleaningOptions> options,
        ILogger<WorkbookCleanerService> logger)
    {
        _archiveValidator = archiveValidator;
        _options = options.Value;
        _logger = logger;
    }

    public Task<CleanedWorkbookBatchResult> CleanWorkbooksAsync(
        IngressBatchResult ingressBatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ingressBatch);

        var cleanedWorkbooks = new List<CleanedWorkbookDto>(ingressBatch.WorkbookStreams.Count);

        foreach (IngressStreamItem workbookItem in ingressBatch.WorkbookStreams)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CleanedWorkbookDto cleaned = CleanWorkbook(
                workbookItem.Content,
                workbookItem.FileName,
                cancellationToken);

            cleanedWorkbooks.Add(cleaned);
        }

        var result = new CleanedWorkbookBatchResult(
            BatchId: ingressBatch.BatchId,
            Workbooks: cleanedWorkbooks,
            ImageStreams: ingressBatch.ImageStreams,
            ExternalImageUrls: ingressBatch.ExternalImageUrls,
            SourceWarnings: ingressBatch.SourceWarnings);

        return Task.FromResult(result);
    }

    public CleanedWorkbookDto CleanWorkbook(
        Stream workbookStream,
        string sourceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workbookStream);

        cancellationToken.ThrowIfCancellationRequested();
        _archiveValidator.Validate(workbookStream, sourceName);

        using var workbook = new XLWorkbook(workbookStream);

        IXLWorksheet? targetWorksheet = workbook.Worksheets.FirstOrDefault(ws =>
            ws.Visibility == XLWorksheetVisibility.Visible &&
            ws.RangeUsed() is { } range &&
            range.LastRow().RowNumber() > 1);

        if (targetWorksheet is null)
        {
            throw new ValidationException("Spreadsheet contains no vehicle data rows.");
        }

        IXLRange usedRange = targetWorksheet.RangeUsed()!;
        int firstCol = usedRange.FirstColumn().ColumnNumber();
        int lastCol = usedRange.LastColumn().ColumnNumber();
        int lastRow = usedRange.LastRow().RowNumber();

        List<(int ColumnNumber, string HeaderName)> activeColumns = ExtractActiveHeaders(
            targetWorksheet,
            firstCol,
            lastCol,
            lastRow,
            cancellationToken);

        if (activeColumns.Count == 0)
        {
            throw new ValidationException("Spreadsheet contains no vehicle data rows.");
        }

        var headers = activeColumns.Select(c => c.HeaderName).ToList();
        var cleanedRows = new List<Dictionary<string, string>>();

        for (int rowNum = 2; rowNum <= lastRow; rowNum++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rowDict = new Dictionary<string, string>(activeColumns.Count);
            bool anyNonEmpty = false;

            foreach ((int colNum, string headerName) in activeColumns)
            {
                string cleanedValue = CleanCell(targetWorksheet.Cell(rowNum, colNum));
                if (cleanedValue.Length > 0)
                {
                    anyNonEmpty = true;
                }
                rowDict[headerName] = cleanedValue;
            }

            if (!anyNonEmpty)
            {
                continue;
            }

            if (cleanedRows.Count >= _options.MaxDataRowsPerWorkbook)
            {
                throw new ValidationException(
                    $"Workbook '{sourceName}' exceeds the maximum limit of {_options.MaxDataRowsPerWorkbook} non-empty data rows.");
            }

            cleanedRows.Add(rowDict);
        }

        if (cleanedRows.Count == 0)
        {
            throw new ValidationException("Spreadsheet contains no vehicle data rows.");
        }

        List<Dictionary<string, string>> sampleRows = SelectDiverseSamples(
            cleanedRows,
            headers,
            _options.SampleRowCount);

        _logger.LogInformation(
            "Cleaned workbook '{SourceName}' worksheet '{WorksheetName}': {HeadersCount} columns, {TotalDataRows} data rows, {SampleCount} sample rows.",
            sourceName,
            targetWorksheet.Name,
            headers.Count,
            cleanedRows.Count,
            sampleRows.Count);

        return new CleanedWorkbookDto(
            SourceName: sourceName,
            WorksheetName: targetWorksheet.Name,
            Headers: headers,
            TotalDataRows: cleanedRows.Count,
            AllCleanedRows: cleanedRows,
            SampleRows: sampleRows);
    }

    public static List<Dictionary<string, string>> SelectDiverseSamples(
        IReadOnlyList<Dictionary<string, string>> allCleanedRows,
        IReadOnlyList<string> headers,
        int sampleCount)
    {
        if (allCleanedRows.Count == 0 || sampleCount <= 0)
        {
            return [];
        }

        if (allCleanedRows.Count <= sampleCount)
        {
            return [.. allCleanedRows];
        }

        var selectedIndices = new HashSet<int>();
        var seenSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: Prioritize rows with distinct combinations across their first 3 populated columns.
        for (int i = 0; i < allCleanedRows.Count && selectedIndices.Count < sampleCount; i++)
        {
            string signature = BuildDiversitySignature(allCleanedRows[i], headers, maxPopulatedColumns: 3);
            if (seenSignatures.Add(signature))
            {
                selectedIndices.Add(i);
            }
        }

        // Pass 2: Backfill up to sampleCount if fewer than sampleCount unique combinations exist.
        for (int i = 0; i < allCleanedRows.Count && selectedIndices.Count < sampleCount; i++)
        {
            selectedIndices.Add(i);
        }

        return selectedIndices
            .OrderBy(idx => idx)
            .Select(idx => allCleanedRows[idx])
            .ToList();
    }

    public static string NormalizeHeaderText(string? rawHeader)
    {
        if (string.IsNullOrEmpty(rawHeader))
        {
            return string.Empty;
        }

        string cleaned = StripInvisibleAndNormalizeSpaces(rawHeader, collapseNewlines: true);
        return MultipleSpacesRegex().Replace(cleaned, " ").Trim();
    }

    public static string CleanCell(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        if (cell.HasHyperlink)
        {
            XLHyperlink hyperlink = cell.GetHyperlink();
            if (hyperlink.IsExternal && hyperlink.ExternalAddress is not null)
            {
                string externalUrl = hyperlink.ExternalAddress.ToString();
                string cleanedUrl = CleanCellValue(externalUrl);
                if (!string.IsNullOrEmpty(cleanedUrl))
                {
                    return cleanedUrl;
                }
            }
        }

        string rawValue = ExtractEvaluatedCellText(cell);
        return CleanCellValue(rawValue);
    }

    public static string CleanCellValue(string? rawValue)
    {
        if (string.IsNullOrEmpty(rawValue))
        {
            return string.Empty;
        }

        string trimmed = StripInvisibleAndNormalizeSpaces(rawValue, collapseNewlines: false).Trim();
        if (trimmed.Length == 0 || SentinelNullValues.Contains(trimmed))
        {
            return string.Empty;
        }

        // Never alter strings starting with http:// or https://
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (NumericWithCommasRegex().IsMatch(trimmed))
        {
            trimmed = trimmed.Replace(",", string.Empty, StringComparison.Ordinal);
        }

        Match trailingZeroMatch = TrailingZeroDecimalRegex().Match(trimmed);
        if (trailingZeroMatch.Success)
        {
            trimmed = trailingZeroMatch.Groups[1].Value;
        }

        return trimmed;
    }

    private static List<(int ColumnNumber, string HeaderName)> ExtractActiveHeaders(
        IXLWorksheet worksheet,
        int firstCol,
        int lastCol,
        int lastRow,
        CancellationToken cancellationToken)
    {
        var columns = new List<(int ColumnNumber, string HeaderName)>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicateCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var canonicalBaseNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int colNum = firstCol; colNum <= lastCol; colNum++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string rawHeader = ExtractEvaluatedCellText(worksheet.Cell(1, colNum));
            string normalized = NormalizeHeaderText(rawHeader);

            if (string.IsNullOrEmpty(normalized))
            {
                if (!ColumnHasNonEmptyData(worksheet, colNum, lastRow, cancellationToken))
                {
                    continue;
                }

                normalized = $"Column_{XLHelper.GetColumnLetterFromNumber(colNum)}";
            }

            string uniqueName = DeduplicateHeaderName(normalized, usedNames, duplicateCounters, canonicalBaseNames);
            columns.Add((colNum, uniqueName));
        }

        return columns;
    }

    private static bool ColumnHasNonEmptyData(
        IXLWorksheet worksheet,
        int colNum,
        int lastRow,
        CancellationToken cancellationToken)
    {
        for (int rowNum = 2; rowNum <= lastRow; rowNum++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(CleanCell(worksheet.Cell(rowNum, colNum))))
            {
                return true;
            }
        }

        return false;
    }

    private static string DeduplicateHeaderName(
        string normalizedHeader,
        HashSet<string> usedNames,
        Dictionary<string, int> duplicateCounters,
        Dictionary<string, string> canonicalBaseNames)
    {
        if (usedNames.Add(normalizedHeader))
        {
            duplicateCounters[normalizedHeader] = 1;
            canonicalBaseNames[normalizedHeader] = normalizedHeader;
            return normalizedHeader;
        }

        string baseName = canonicalBaseNames.TryGetValue(normalizedHeader, out string? canonical)
            ? canonical
            : normalizedHeader;

        int suffix = duplicateCounters.TryGetValue(baseName, out int current) ? current + 1 : 2;
        string candidate = $"{baseName}_{suffix}";
        while (!usedNames.Add(candidate))
        {
            suffix++;
            candidate = $"{baseName}_{suffix}";
        }

        duplicateCounters[baseName] = suffix;
        return candidate;
    }

    private static string ExtractEvaluatedCellText(IXLCell cell)
    {
        try
        {
            XLCellValue evaluated = cell.Value;
            if (evaluated.IsBlank)
            {
                return string.Empty;
            }

            return cell.GetFormattedString(CultureInfo.InvariantCulture);
        }
        catch
        {
            XLCellValue cached = cell.CachedValue;
            return cached.IsBlank ? string.Empty : cached.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string StripInvisibleAndNormalizeSpaces(string input, bool collapseNewlines)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            if (Array.IndexOf(InvisibleChars, ch) >= 0)
            {
                continue;
            }

            if (ch == '\u00A0')
            {
                sb.Append(' ');
                continue;
            }

            if (collapseNewlines && (ch == '\r' || ch == '\n'))
            {
                sb.Append(' ');
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string BuildDiversitySignature(
        Dictionary<string, string> row,
        IReadOnlyList<string> headers,
        int maxPopulatedColumns)
    {
        var parts = new List<string>(maxPopulatedColumns);
        foreach (string header in headers)
        {
            if (row.TryGetValue(header, out string? value) && !string.IsNullOrEmpty(value))
            {
                parts.Add($"{header}={value}");
                if (parts.Count == maxPopulatedColumns)
                {
                    break;
                }
            }
        }

        return string.Join('\u001F', parts);
    }

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultipleSpacesRegex();

    [GeneratedRegex(@"^[+-]?\d{1,3}(?:,\d{2,3})+(?:\.\d+)?$")]
    private static partial Regex NumericWithCommasRegex();

    [GeneratedRegex(@"^([+-]?\d+)\.0+$")]
    private static partial Regex TrailingZeroDecimalRegex();
}
