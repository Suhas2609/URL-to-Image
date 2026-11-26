using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.ImageProcessing;
using VehicleImage.Api.Models;
using VehicleImage.Api.Retrieval;
using VehicleImage.Api.Security;
using VehicleImage.Api.Storage;

namespace VehicleImage.Api.Services;

public sealed class ImageIngestionService : IImageIngestionService
{
    private readonly UrlValidator _urlValidator;
    private readonly RetrievalOrchestrator _orchestrator;
    private readonly ImageValidator _imageValidator;
    private readonly IImageStorage _imageStorage;
    private readonly RetrievalOptions _retrievalOptions;
    private readonly ILogger<ImageIngestionService> _logger;

    public ImageIngestionService(
        UrlValidator urlValidator,
        RetrievalOrchestrator orchestrator,
        ImageValidator imageValidator,
        IImageStorage imageStorage,
        IOptions<RetrievalOptions> retrievalOptions,
        ILogger<ImageIngestionService> logger)
    {
        _urlValidator = urlValidator;
        _orchestrator = orchestrator;
        _imageValidator = imageValidator;
        _imageStorage = imageStorage;
        _retrievalOptions = retrievalOptions.Value;
        _logger = logger;
    }

    public async Task<IngestedImage> IngestAsync(
        string imageUrl,
        CancellationToken cancellationToken = default)
    {
        Uri validatedSourceUri = _urlValidator.Validate(imageUrl);
        return await IngestSingleUriAsync(validatedSourceUri, cancellationToken);
    }

    public async Task<MultiImageIngestionResult> IngestMultipleAsync(
        IReadOnlyList<string> sourceUrls,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceUrls);

        int maxImages = Math.Max(1, _retrievalOptions.MaxImagesPerRequest);
        var succeeded = new List<IngestedImage>();
        var failed = new List<IngestionItemOutcome>();
        var skipped = new List<IngestionItemOutcome>();
        ImageIngestionException? lastException = null;
        int totalDiscovered = 0;

        try
        {
            for (int i = 0; i < sourceUrls.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string rawUrl = sourceUrls[i];
                int remainingBudget = maxImages - succeeded.Count;

                if (remainingBudget <= 0)
                {
                    totalDiscovered++;
                    skipped.Add(new IngestionItemOutcome(
                        SourceUrl: rawUrl,
                        OriginalFileName: null,
                        ErrorCode: ErrorCodes.ImageLimitReached,
                        ErrorMessage: $"Skipped source URL because the maximum of {maxImages} images per request was reached.",
                        SkippedDueToLimit: true));
                    continue;
                }

                Uri validatedSourceUri;
                try
                {
                    validatedSourceUri = _urlValidator.Validate(rawUrl);
                }
                catch (ImageIngestionException ex)
                {
                    lastException = ex;
                    totalDiscovered++;
                    failed.Add(new IngestionItemOutcome(
                        SourceUrl: rawUrl,
                        OriginalFileName: null,
                        ErrorCode: ex.Code,
                        ErrorMessage: ex.Message));
                    continue;
                }

                if (_orchestrator.IsGoogleDriveFolder(validatedSourceUri))
                {
                    try
                    {
                        await foreach (DriveFolderItemResult item in _orchestrator
                            .RetrieveDriveFolderAsync(validatedSourceUri, () => maxImages - succeeded.Count, cancellationToken)
                            .WithCancellation(cancellationToken))
                        {
                            totalDiscovered += item.DiscoveredCountInPage;

                            if (item.Skipped is not null)
                            {
                                skipped.Add(item.Skipped);
                                continue;
                            }

                            if (item.Failure is not null)
                            {
                                failed.Add(item.Failure);
                                continue;
                            }

                            if (item.Image is not null)
                            {
                                await using (item.Image)
                                {
                                    try
                                    {
                                        IngestedImage saved = await ValidateAndStoreAsync(
                                            item.Image,
                                            validatedSourceUri,
                                            cancellationToken);
                                        succeeded.Add(saved);
                                    }
                                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                    {
                                        throw;
                                    }
                                    catch (ImageIngestionException ex)
                                    {
                                        lastException = ex;
                                        failed.Add(new IngestionItemOutcome(
                                            SourceUrl: item.Image.FinalSourceUrl.AbsoluteUri,
                                            OriginalFileName: item.Image.OriginalFileName,
                                            ErrorCode: ex.Code,
                                            ErrorMessage: ex.Message));
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (ImageIngestionException ex)
                    {
                        lastException = ex;
                        totalDiscovered++;
                        failed.Add(new IngestionItemOutcome(
                            SourceUrl: validatedSourceUri.AbsoluteUri,
                            OriginalFileName: null,
                            ErrorCode: ex.Code,
                            ErrorMessage: ex.Message));
                    }
                }
                else
                {
                    totalDiscovered++;
                    try
                    {
                        IngestedImage ingested = await IngestSingleUriAsync(validatedSourceUri, cancellationToken);
                        succeeded.Add(ingested);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (ImageIngestionException ex)
                    {
                        lastException = ex;
                        failed.Add(new IngestionItemOutcome(
                            SourceUrl: validatedSourceUri.AbsoluteUri,
                            OriginalFileName: null,
                            ErrorCode: ex.Code,
                            ErrorMessage: ex.Message));
                    }
                }
            }

            if (succeeded.Count == 0 && failed.Count == 1 && lastException is not null)
            {
                throw lastException;
            }

            if (succeeded.Count == 0 && failed.Count > 0)
            {
                IngestionItemOutcome firstFailure = failed[0];
                throw new ImageIngestionException(
                    firstFailure.ErrorCode,
                    firstFailure.ErrorMessage,
                    isTransient: false);
            }

            if (succeeded.Count == 0)
            {
                throw ImageIngestionException.NoImageFound();
            }

            return new MultiImageIngestionResult(
                SubmittedSourceCount: sourceUrls.Count,
                TotalDiscovered: totalDiscovered,
                Succeeded: succeeded,
                Failed: failed,
                Skipped: skipped);
        }
        catch
        {
            await CleanupStoredFilesAsync(succeeded);
            throw;
        }
    }

    private async Task<IngestedImage> IngestSingleUriAsync(
        Uri validatedSourceUri,
        CancellationToken cancellationToken)
    {
        ImageIngestionException? lastValidationFailure = null;
        int candidateNumber = 0;

        await foreach (var retrieved in _orchestrator.RetrieveCandidatesAsync(validatedSourceUri, cancellationToken))
        {
            candidateNumber++;
            await using (retrieved)
            {
                try
                {
                    return await ValidateAndStoreAsync(retrieved, validatedSourceUri, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ImageIngestionException ex)
                {
                    lastValidationFailure = ex;
                    _logger.LogInformation(
                        "Candidate {CandidateNumber} from {FinalSourceUrl} (strategy={Strategy}) failed image validation [{Code}]: {Message}",
                        candidateNumber,
                        UrlValidator.RedactForLogging(retrieved.FinalSourceUrl),
                        retrieved.Strategy,
                        ex.Code,
                        ex.Message);
                }
            }
        }

        if (lastValidationFailure is not null)
        {
            throw lastValidationFailure;
        }

        throw ImageIngestionException.NoImageFound();
    }

    private async Task<IngestedImage> ValidateAndStoreAsync(
        RetrievedImage retrieved,
        Uri validatedSourceUri,
        CancellationToken cancellationToken)
    {
        ImageMetadata metadata = await _imageValidator.ValidateAsync(retrieved.Content, cancellationToken);

        string storageKey = await _imageStorage.SaveAsync(
            retrieved.Content,
            metadata.FileExtension,
            cancellationToken);

        string formatString = metadata.Format switch
        {
            ImageFormatKind.Jpeg => "JPEG",
            ImageFormatKind.Png => "PNG",
            ImageFormatKind.WebP => "WebP",
            _ => metadata.Format.ToString().ToUpperInvariant()
        };

        long totalPixels = (long)metadata.Width * metadata.Height;

        return new IngestedImage(
            ImageId: Guid.NewGuid(),
            StorageKey: storageKey,
            ContentType: metadata.ContentType,
            Format: formatString,
            FileSize: metadata.FileSize,
            Width: metadata.Width,
            Height: metadata.Height,
            TotalPixels: totalPixels,
            OriginalFileName: retrieved.OriginalFileName,
            Sha256: metadata.Sha256,
            SourceUrl: validatedSourceUri.AbsoluteUri,
            FinalSourceUrl: retrieved.FinalSourceUrl.AbsoluteUri,
            RetrievalStrategy: retrieved.Strategy);
    }

    private async Task CleanupStoredFilesAsync(IEnumerable<IngestedImage> images)
    {
        foreach (IngestedImage image in images)
        {
            try
            {
                await _imageStorage.DeleteAsync(image.StorageKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Orphaned file alert: cleanup failed for storage key {StorageKey} during aborted multi-image ingestion.",
                    image.StorageKey);
            }
        }
    }
}
