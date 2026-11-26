namespace VehicleImage.Api.Models;

public sealed record IngestionItemOutcome(
    string SourceUrl,
    string? OriginalFileName,
    string ErrorCode,
    string ErrorMessage,
    bool SkippedDueToLimit = false
);

public sealed record MultiImageIngestionResult(
    int SubmittedSourceCount,
    int TotalDiscovered,
    IReadOnlyList<IngestedImage> Succeeded,
    IReadOnlyList<IngestionItemOutcome> Failed,
    IReadOnlyList<IngestionItemOutcome> Skipped
);
