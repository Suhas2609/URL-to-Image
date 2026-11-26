namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record ImageIngestionFailureItem(
    string SourceUrl,
    string? OriginalFileName,
    string ErrorCode,
    string ErrorMessage,
    bool SkippedDueToLimit = false
);
