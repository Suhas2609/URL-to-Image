namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record ImageSubmissionResponse(
    Guid VehicleId,
    Guid ImageId,
    string Status,
    string ImageUrl,
    int SubmittedSourceCount = 1,
    int TotalDiscovered = 1,
    int SuccessfulCount = 1,
    int FailedCount = 0,
    int SkippedCount = 0,
    IReadOnlyList<VehicleImageItemResponse>? Images = null,
    IReadOnlyList<ImageIngestionFailureItem>? Failures = null,
    IReadOnlyList<ImageIngestionFailureItem>? Skipped = null
);
