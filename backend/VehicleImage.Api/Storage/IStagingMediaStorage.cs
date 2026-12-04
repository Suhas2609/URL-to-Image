using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Storage;

public interface IStagingMediaStorage
{
    Task<StagedS3ObjectResult> StageImageAsync(
        Guid batchId,
        string candidateId,
        int index,
        Stream validatedImageStream,
        string extension,
        string contentType,
        CancellationToken cancellationToken = default);

    Task DeleteBatchStagingAsync(
        Guid batchId,
        CancellationToken cancellationToken = default);

    Task<PromotedS3ObjectResult> PromoteStagedImageAsync(
        string stagingKey,
        Guid vehicleId,
        int displayOrder,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenPromotedImageAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task DeletePromotedKeysAsync(
        IEnumerable<string> promotedKeys,
        CancellationToken cancellationToken = default);
}