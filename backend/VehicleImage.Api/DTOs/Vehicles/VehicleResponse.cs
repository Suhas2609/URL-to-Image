namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record VehicleResponse(
    Guid Id,
    string Make,
    string Model,
    string? Variant,
    int Year,
    Guid? ImageId,
    string? ImageUrl,
    string ImageStatus,
    string? ContentType,
    long? FileSize,
    int? Width,
    int? Height,
    string? Format,
    string? RetrievalStrategy,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<VehicleImageItemResponse>? Images = null,
    string? VinOrStockNumber = null,
    int? KmRan = null,
    string? FuelType = null,
    string? Transmission = null,
    decimal? AskingPrice = null,
    string? Description = null,
    string? MetadataJson = null
);
