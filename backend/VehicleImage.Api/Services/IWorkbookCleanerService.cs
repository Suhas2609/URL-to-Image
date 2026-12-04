using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public interface IWorkbookCleanerService
{
    Task<CleanedWorkbookBatchResult> CleanWorkbooksAsync(
        IngressBatchResult ingressBatch,
        CancellationToken cancellationToken = default);

    CleanedWorkbookDto CleanWorkbook(
        Stream workbookStream,
        string sourceName,
        CancellationToken cancellationToken = default);
}
