using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public interface IPhase3StagingOrchestrator
{
    Task<StagedBatchResponse> StageBatchAsync(
        CleanedWorkbookBatchResult cleanedBatch,
        IReadOnlyList<MappedVehicleCandidate> candidates,
        ColumnMappingResult? primaryMapping = null,
        CancellationToken cancellationToken = default);
}
