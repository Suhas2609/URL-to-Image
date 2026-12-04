using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public interface IAiDescriptionClient
{
    Task<IReadOnlyList<VehicleDescriptionOutput>> GenerateDescriptionsAsync(
        IReadOnlyList<VehicleDescriptionInput> vehicles,
        CancellationToken cancellationToken = default);
}
