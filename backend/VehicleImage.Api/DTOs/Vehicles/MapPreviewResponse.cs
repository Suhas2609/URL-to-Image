using VehicleImage.Api.Models;

namespace VehicleImage.Api.DTOs.Vehicles;

public sealed record MapPreviewResponse(
    Guid BatchId,
    int TotalVehicles,
    int ReadyCount,
    int NeedsAttentionCount,
    ColumnMappingResult? ColumnMapping,
    List<MappedVehicleCandidate> Vehicles,
    IReadOnlyList<string> SourceWarnings
);
