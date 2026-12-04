using VehicleImage.Api.DTOs.Vehicles;

namespace VehicleImage.Api.Services;

public interface IPhase5CommitService
{
    Task<CommitStagedBatchResponse> CommitBatchAsync(
        CommitStagedBatchRequest request,
        CancellationToken cancellationToken = default);
}
