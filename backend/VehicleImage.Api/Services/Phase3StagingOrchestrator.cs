using System.Net;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.ImageProcessing;
using VehicleImage.Api.Models;
using VehicleImage.Api.Retrieval;
using VehicleImage.Api.Security;
using VehicleImage.Api.Storage;

namespace VehicleImage.Api.Services;

public sealed class Phase3StagingOrchestrator : IPhase3StagingOrchestrator
{
    private readonly IAiDescriptionClient _aiDescriptionClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UrlValidator _urlValidator;
    private readonly GoogleDriveApiRetriever _googleDriveRetriever;
    private readonly ImageValidator _imageValidator;
    private readonly IStagingMediaStorage _stagingMediaStorage;
    private readonly AwsS3Options _s3Options;
    private readonly RetrievalOptions _retrievalOptions;
    private readonly ILogger<Phase3StagingOrchestrator> _logger;

    public Phase3StagingOrchestrator(
        IAiDescriptionClient aiDescriptionClient,
        IHttpClientFactory httpClientFactory,
        UrlValidator urlValidator,
        GoogleDriveApiRetriever googleDriveRetriever,
        ImageValidator imageValidator,
        IStagingMediaStorage stagingMediaStorage,
        IOptions<AwsS3Options> s3Options,
        IOptions<RetrievalOptions> retrievalOptions,
        ILogger<Phase3StagingOrchestrator> logger)
    {
        _aiDescriptionClient = aiDescriptionClient;
        _httpClientFactory = httpClientFactory;
        _urlValidator = urlValidator;
        _googleDriveRetriever = googleDriveRetriever;
        _imageValidator = imageValidator;
        _stagingMediaStorage = stagingMediaStorage;
        _s3Options = s3Options.Value;
        _retrievalOptions = retrievalOptions.Value;
        _logger = logger;
    }

    public async Task<StagedBatchResponse> StageBatchAsync(
        CleanedWorkbookBatchResult cleanedBatch,
        IReadOnlyList<MappedVehicleCandidate> candidates,
        ColumnMappingResult? primaryMapping = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cleanedBatch);
        ArgumentNullException.ThrowIfNull(candidates);

        var warnings = cleanedBatch.SourceWarnings.ToList();

        if (candidates.Count == 0)
        {
            return new StagedBatchResponse(
                BatchId: cleanedBatch.BatchId,
                TotalVehicles: 0,
                ReadyCount: 0,
                NeedsAttentionCount: 0,
                TotalStagedImages: 0,
                TotalFailedImages: 0,
                ColumnMapping: primaryMapping,
                Vehicles: [],
                SourceWarnings: warnings);
        }

        string[] candidateIds = Enumerable.Range(0, candidates.Count)
            .Select(i => $"cand-{i + 1:D4}")
            .ToArray();

        // Copy local Phase 0 image streams once so bounded parallel staging never races on stream positions.
        List<LocalImageAsset> localAssets = await MaterializeLocalAssetsAsync(cleanedBatch.ImageStreams, cancellationToken);

        // Branch A: AI description enrichment (strictly text specs + metadata, excluding image URLs)
        Task<Dictionary<string, VehicleDescriptionOutput>> descriptionTask =
            EnrichDescriptionsAsync(candidates, candidateIds, warnings, cancellationToken);

        // Branch B: Image download/local validation + S3 staging with bounded concurrency
        Task<CandidateMediaOutcome[]> mediaTask =
            StageAllCandidateImagesAsync(cleanedBatch.BatchId, candidates, candidateIds, localAssets, cancellationToken);

        await Task.WhenAll(descriptionTask, mediaTask);

        Dictionary<string, VehicleDescriptionOutput> descriptionsById = descriptionTask.Result;
        CandidateMediaOutcome[] mediaOutcomes = mediaTask.Result;

        var stagedVehicles = new List<StagedVehicleItem>(candidates.Count);
        int totalStagedImages = 0;
        int totalFailedImages = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            MappedVehicleCandidate candidate = candidates[i];
            string candidateId = candidateIds[i];
            CandidateMediaOutcome media = mediaOutcomes[i];

            descriptionsById.TryGetValue(candidateId, out VehicleDescriptionOutput? descOutput);

            string resolvedDescription = descOutput is not null
                ? descOutput.Description
                : candidate.Description ?? string.Empty;
            bool wasGenerated = descOutput?.WasGenerated ?? false;
            string? descriptionError = descOutput?.Error;

            var missingFields = candidate.MissingFields.ToList();
            if (media.StagedImages.Count == 0 &&
                !missingFields.Contains("Images", StringComparer.OrdinalIgnoreCase))
            {
                missingFields.Add("Images");
            }

            string validationStatus = missingFields.Count == 0 ? "Ready" : "NeedsAttention";

            totalStagedImages += media.StagedImages.Count;
            totalFailedImages += media.FailedImages.Count;

            stagedVehicles.Add(new StagedVehicleItem(
                CandidateId: candidateId,
                Make: candidate.Make,
                Model: candidate.Model,
                Variant: candidate.Variant,
                Year: candidate.Year,
                VinOrStockNumber: candidate.VinOrStockNumber,
                KmRan: candidate.KmRan,
                FuelType: candidate.FuelType,
                Transmission: candidate.Transmission,
                AskingPrice: candidate.AskingPrice,
                Description: resolvedDescription,
                DescriptionGenerated: wasGenerated,
                DescriptionError: descriptionError,
                StagedImages: media.StagedImages,
                FailedImages: media.FailedImages,
                Metadata: candidate.Metadata,
                MetadataJson: candidate.MetadataJson,
                ValidationStatus: validationStatus,
                MissingFields: missingFields,
                SourceWorkbook: candidate.SourceWorkbook));
        }

        int readyCount = stagedVehicles.Count(v => string.Equals(v.ValidationStatus, "Ready", StringComparison.Ordinal));
        int needsAttentionCount = stagedVehicles.Count - readyCount;

        return new StagedBatchResponse(
            BatchId: cleanedBatch.BatchId,
            TotalVehicles: stagedVehicles.Count,
            ReadyCount: readyCount,
            NeedsAttentionCount: needsAttentionCount,
            TotalStagedImages: totalStagedImages,
            TotalFailedImages: totalFailedImages,
            ColumnMapping: primaryMapping,
            Vehicles: stagedVehicles,
            SourceWarnings: warnings);
    }

    private async Task<Dictionary<string, VehicleDescriptionOutput>> EnrichDescriptionsAsync(
        IReadOnlyList<MappedVehicleCandidate> candidates,
        string[] candidateIds,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var inputs = new List<VehicleDescriptionInput>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            MappedVehicleCandidate c = candidates[i];
            inputs.Add(new VehicleDescriptionInput
            {
                CandidateId = candidateIds[i],
                Make = c.Make,
                Model = c.Model,
                Variant = c.Variant,
                Year = c.Year,
                VinOrStockNumber = c.VinOrStockNumber,
                KmRan = c.KmRan,
                FuelType = c.FuelType,
                Transmission = c.Transmission,
                AskingPrice = c.AskingPrice,
                ExistingDescription = c.Description,
                Metadata = c.Metadata
            });
        }

        try
        {
            IReadOnlyList<VehicleDescriptionOutput> outputs =
                await _aiDescriptionClient.GenerateDescriptionsAsync(inputs, cancellationToken);

            return outputs
                .GroupBy(o => o.CandidateId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI description batch enrichment failed; continuing with fallback descriptions.");
            warnings.Add($"AI description enrichment unavailable: {ex.Message}");

            return inputs.ToDictionary(
                input => input.CandidateId,
                input => new VehicleDescriptionOutput
                {
                    CandidateId = input.CandidateId,
                    Description = input.ExistingDescription ?? string.Empty,
                    WasGenerated = false,
                    Error = ex.Message
                },
                StringComparer.Ordinal);
        }
    }

    private async Task<CandidateMediaOutcome[]> StageAllCandidateImagesAsync(
        Guid batchId,
        IReadOnlyList<MappedVehicleCandidate> candidates,
        string[] candidateIds,
        List<LocalImageAsset> localAssets,
        CancellationToken cancellationToken)
    {
        int concurrency = Math.Max(1, _s3Options.MaxImageDownloadConcurrency);
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);

        // Build case-insensitive filename lookup for uploaded Phase 0 image streams.
        var byFileName = new Dictionary<string, LocalImageAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (LocalImageAsset asset in localAssets)
        {
            byFileName.TryAdd(asset.FileName, asset);
            string baseName = Path.GetFileName(asset.FileName);
            if (!string.IsNullOrEmpty(baseName))
            {
                byFileName.TryAdd(baseName, asset);
            }
        }

        Task<CandidateMediaOutcome>[] perCandidateTasks = new Task<CandidateMediaOutcome>[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            perCandidateTasks[i] = StageCandidateImagesAsync(
                batchId,
                candidateIds[i],
                candidates[i],
                localAssets,
                byFileName,
                semaphore,
                cancellationToken);
        }

        return await Task.WhenAll(perCandidateTasks);
    }

    private async Task<CandidateMediaOutcome> StageCandidateImagesAsync(
        Guid batchId,
        string candidateId,
        MappedVehicleCandidate candidate,
        List<LocalImageAsset> localAssets,
        Dictionary<string, LocalImageAsset> localByName,
        SemaphoreSlim semaphore,
        CancellationToken cancellationToken)
    {
        var sources = ResolveCandidateSources(candidate, localAssets, localByName);
        if (sources.Count == 0)
        {
            return new CandidateMediaOutcome([], []);
        }

        Task<ImageSlotOutcome>[] slotTasks = new Task<ImageSlotOutcome>[sources.Count];
        for (int idx = 0; idx < sources.Count; idx++)
        {
            int slotNumber = idx + 1;
            ImageSourceSpec sourceSpec = sources[idx];
            slotTasks[idx] = ProcessSingleImageSlotAsync(
                batchId,
                candidateId,
                slotNumber,
                sourceSpec,
                semaphore,
                cancellationToken);
        }

        ImageSlotOutcome[] results = await Task.WhenAll(slotTasks);

        var stagedImages = new List<StagedImageItem>();
        var failedImages = new List<StagedImageFailure>();
        int displayOrder = 1;

        foreach (ImageSlotOutcome slot in results)
        {
            if (slot.Staged is not null)
            {
                stagedImages.Add(slot.Staged with
                {
                    DisplayOrder = displayOrder,
                    IsPrimary = displayOrder == 1
                });
                displayOrder++;
            }
            else if (slot.Failure is not null)
            {
                failedImages.Add(slot.Failure);
            }
        }

        return new CandidateMediaOutcome(stagedImages, failedImages);
    }

    private static List<ImageSourceSpec> ResolveCandidateSources(
        MappedVehicleCandidate candidate,
        List<LocalImageAsset> localAssets,
        Dictionary<string, LocalImageAsset> localByName)
    {
        var specs = new List<ImageSourceSpec>();
        var usedLocalFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawToken in candidate.ImageUrls)
        {
            string token = rawToken.Trim();
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            if (localByName.TryGetValue(token, out LocalImageAsset? matchedLocal) ||
                localByName.TryGetValue(Path.GetFileName(token), out matchedLocal))
            {
                if (usedLocalFileNames.Add(matchedLocal.FileName))
                {
                    specs.Add(new ImageSourceSpec(token, matchedLocal));
                }
            }
            else
            {
                specs.Add(new ImageSourceSpec(token, null));
            }
        }

        // Also match local folder images prefixed with the vehicle's VIN / stock number if not already referenced.
        if (!string.IsNullOrWhiteSpace(candidate.VinOrStockNumber))
        {
            string vinPrefix = candidate.VinOrStockNumber.Trim();
            foreach (LocalImageAsset asset in localAssets)
            {
                string fileNameOnly = Path.GetFileNameWithoutExtension(asset.FileName);
                bool matchesVinPrefix =
                    string.Equals(fileNameOnly, vinPrefix, StringComparison.OrdinalIgnoreCase) ||
                    fileNameOnly.StartsWith(vinPrefix + "_", StringComparison.OrdinalIgnoreCase) ||
                    fileNameOnly.StartsWith(vinPrefix + "-", StringComparison.OrdinalIgnoreCase) ||
                    fileNameOnly.StartsWith(vinPrefix + " ", StringComparison.OrdinalIgnoreCase);

                if (matchesVinPrefix && usedLocalFileNames.Add(asset.FileName))
                {
                    specs.Add(new ImageSourceSpec(asset.FileName, asset));
                }
            }
        }

        return specs;
    }

    private async Task<ImageSlotOutcome> ProcessSingleImageSlotAsync(
        Guid batchId,
        string candidateId,
        int slotIndex,
        ImageSourceSpec sourceSpec,
        SemaphoreSlim semaphore,
        CancellationToken cancellationToken)
    {
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            if (sourceSpec.LocalAsset is not null)
            {
                using var localStream = new MemoryStream(sourceSpec.LocalAsset.Bytes, writable: false);
                ImageMetadata metadata = await _imageValidator.ValidateAsync(localStream, cancellationToken);
                localStream.Position = 0;

                StagedS3ObjectResult uploaded = await _stagingMediaStorage.StageImageAsync(
                    batchId,
                    candidateId,
                    slotIndex,
                    localStream,
                    metadata.FileExtension,
                    metadata.ContentType,
                    cancellationToken);

                return new ImageSlotOutcome(
                    new StagedImageItem(
                        StagingKey: uploaded.StagingKey,
                        PreviewUrl: uploaded.PreviewUrl,
                        DisplayOrder: slotIndex,
                        IsPrimary: false,
                        ContentType: uploaded.ContentType,
                        SizeBytes: uploaded.SizeBytes,
                        Status: "Staged",
                        Width: metadata.Width,
                        Height: metadata.Height,
                        Sha256: metadata.Sha256),
                    null);
            }

            using var downloadedStream = await FetchExternalImageAsync(sourceSpec.SourceLabel, cancellationToken);
            ImageMetadata remoteMetadata = await _imageValidator.ValidateAsync(downloadedStream, cancellationToken);
            downloadedStream.Position = 0;

            StagedS3ObjectResult remoteUploaded = await _stagingMediaStorage.StageImageAsync(
                batchId,
                candidateId,
                slotIndex,
                downloadedStream,
                remoteMetadata.FileExtension,
                remoteMetadata.ContentType,
                cancellationToken);

            return new ImageSlotOutcome(
                new StagedImageItem(
                    StagingKey: remoteUploaded.StagingKey,
                    PreviewUrl: remoteUploaded.PreviewUrl,
                    DisplayOrder: slotIndex,
                    IsPrimary: false,
                    ContentType: remoteUploaded.ContentType,
                    SizeBytes: remoteUploaded.SizeBytes,
                    Status: "Staged",
                    Width: remoteMetadata.Width,
                    Height: remoteMetadata.Height,
                    Sha256: remoteMetadata.Sha256),
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string safeSource = Uri.TryCreate(sourceSpec.SourceLabel, UriKind.Absolute, out Uri? parsedLogUri)
                ? UrlValidator.RedactForLogging(parsedLogUri)
                : sourceSpec.SourceLabel;
            _logger.LogDebug(ex, "Image staging failed for candidate {CandidateId} source '{Source}'", candidateId, safeSource);
            return new ImageSlotOutcome(
                null,
                new StagedImageFailure(
                    SourceUrl: sourceSpec.SourceLabel,
                    Reason: ex.Message,
                    Status: "Failed"));
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<MemoryStream> FetchExternalImageAsync(string rawUrl, CancellationToken cancellationToken)
    {
        Uri currentUri = _urlValidator.Validate(rawUrl);

        if (_googleDriveRetriever.CanHandle(currentUri))
        {
            using RetrievedImage driveImage = await _googleDriveRetriever.RetrieveFileAsync(currentUri, cancellationToken);
            if (driveImage.Content is MemoryStream ms)
            {
                return new MemoryStream(ms.ToArray(), writable: false);
            }

            var copy = new MemoryStream();
            await driveImage.Content.CopyToAsync(copy, cancellationToken);
            copy.Position = 0;
            return copy;
        }

        HttpClient client = _httpClientFactory.CreateClient(IngressSourceResolver.SsrfGuardedHttpClientName);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_retrievalOptions.TimeoutSeconds));

        int redirects = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd(_retrievalOptions.UserAgent);

            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
            {
                redirects++;
                if (redirects > _retrievalOptions.MaxRedirects)
                {
                    throw ImageIngestionException.RedirectLimitExceeded(_retrievalOptions.MaxRedirects);
                }

                Uri nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                currentUri = _urlValidator.Validate(nextUri.AbsoluteUri);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw ImageIngestionException.HttpNotFound();
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw ImageIngestionException.HttpUnauthorized();
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw ImageIngestionException.HttpForbidden();
            }

            if (!response.IsSuccessStatusCode)
            {
                throw ImageIngestionException.HttpError((int)response.StatusCode);
            }

            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > _retrievalOptions.MaxDownloadBytes)
            {
                throw ImageIngestionException.ImageTooLarge(_retrievalOptions.MaxDownloadBytes);
            }

            await using Stream networkStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            return await ReadBoundedAsync(networkStream, _retrievalOptions.MaxDownloadBytes, timeoutCts.Token);
        }
    }

    private static async Task<MemoryStream> ReadBoundedAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        var result = new MemoryStream();
        long totalRead = 0;

        try
        {
            while (true)
            {
                int bytesRead = await stream.ReadAsync(buffer, cancellationToken);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    throw ImageIngestionException.ImageTooLarge(maxBytes);
                }

                result.Write(buffer, 0, bytesRead);
            }

            result.Position = 0;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static async Task<List<LocalImageAsset>> MaterializeLocalAssetsAsync(
        IReadOnlyList<IngressStreamItem> imageStreams,
        CancellationToken cancellationToken)
    {
        var assets = new List<LocalImageAsset>(imageStreams.Count);
        foreach (IngressStreamItem item in imageStreams)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (item.Content is MemoryStream ms)
            {
                assets.Add(new LocalImageAsset(item.FileName, ms.ToArray()));
            }
            else
            {
                if (item.Content.CanSeek)
                {
                    item.Content.Position = 0;
                }
                using var copy = new MemoryStream();
                await item.Content.CopyToAsync(copy, cancellationToken);
                assets.Add(new LocalImageAsset(item.FileName, copy.ToArray()));
            }
        }
        return assets;
    }

    private sealed record LocalImageAsset(string FileName, byte[] Bytes);

    private sealed record ImageSourceSpec(string SourceLabel, LocalImageAsset? LocalAsset);

    private sealed record ImageSlotOutcome(StagedImageItem? Staged, StagedImageFailure? Failure);

    private sealed record CandidateMediaOutcome(
        List<StagedImageItem> StagedImages,
        List<StagedImageFailure> FailedImages);
}
