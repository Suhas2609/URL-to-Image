namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record AddVehicleImagesResponse(
    VehicleResponse Vehicle,
    int SubmittedSourceCount,
    int TotalDiscovered,
    int SuccessfulCount,
    int FailedCount,
    int SkippedCount,
    IReadOnlyList<VehicleImageItemResponse> AddedImages,
    IReadOnlyList<ImageIngestionFailureItem> Failures,
    IReadOnlyList<ImageIngestionFailureItem> Skipped
);
