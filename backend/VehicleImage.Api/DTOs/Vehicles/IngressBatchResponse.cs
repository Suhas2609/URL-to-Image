namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record IngressFileMetadataItem(
    string FileName,
    string ContentType,
    long FileSize,
    string SourceKind,
    string? SourceReference
);

public sealed record IngressBatchResponse(
    Guid BatchId,
    int WorkbookCount,
    int ImageCount,
    int ExternalImageUrlCount,
    IReadOnlyList<IngressFileMetadataItem> Workbooks,
    IReadOnlyList<IngressFileMetadataItem> Images,
    IReadOnlyList<string> ExternalImageUrls,
    IReadOnlyList<string> SourceWarnings
);
