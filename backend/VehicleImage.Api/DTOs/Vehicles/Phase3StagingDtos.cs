using VehicleImage.Api.Models;

namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record StagedBatchResponse(
    Guid BatchId,
    int TotalVehicles,
    int ReadyCount,
    int NeedsAttentionCount,
    int TotalStagedImages,
    int TotalFailedImages,
    ColumnMappingResult? ColumnMapping,
    List<StagedVehicleItem> Vehicles,
    IReadOnlyList<string> SourceWarnings
);

public sealed record RegenerateDescriptionRequest(
    string? CandidateId,
    string? Make,
    string? Model,
    string? Variant,
    int? Year,
    string? VinOrStockNumber,
    int? KmRan,
    string? FuelType,
    string? Transmission,
    decimal? AskingPrice,
    string? ExistingDescription,
    Dictionary<string, string>? Metadata
);

public sealed record RegenerateDescriptionResponse(
    string CandidateId,
    string Description,
    bool WasGenerated,
    string? Error
);
