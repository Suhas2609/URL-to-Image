namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record CleanedWorkbookPreviewItem(
    string SourceName,
    string WorksheetName,
    List<string> Headers,
    int TotalDataRows,
    List<Dictionary<string, string>> SampleRows
);

public sealed record WorkbookCleanPreviewResponse(
    Guid BatchId,
    int WorkbookCount,
    int ImageCount,
    int ExternalImageUrlCount,
    IReadOnlyList<CleanedWorkbookPreviewItem> Workbooks,
    IReadOnlyList<IngressFileMetadataItem> Images,
    IReadOnlyList<string> ExternalImageUrls,
    IReadOnlyList<string> SourceWarnings
);
