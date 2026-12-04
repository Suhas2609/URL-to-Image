namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record VehicleImageItemResponse(
    Guid Id,
    string ImageUrl,
    string Status,
    string ContentType,
    string? OriginalFileName,
    long FileSize,
    int Width,
    int Height,
    long TotalPixels,
    string Format,
    string RetrievalStrategy,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    int DisplayOrder = 1,
    bool IsPrimary = false
);
