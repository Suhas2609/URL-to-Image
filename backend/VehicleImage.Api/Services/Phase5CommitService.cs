using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Data;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Entities;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Storage;
using VehicleImageEntity = VehicleImage.Api.Entities.VehicleImage;

namespace VehicleImage.Api.Services;

public sealed class Phase5CommitService : IPhase5CommitService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IStagingMediaStorage _stagingMediaStorage;
    private readonly AwsS3Options _s3Options;
    private readonly ILogger<Phase5CommitService> _logger;

    public Phase5CommitService(
        ApplicationDbContext dbContext,
        IStagingMediaStorage stagingMediaStorage,
        IOptions<AwsS3Options> s3Options,
        ILogger<Phase5CommitService> logger)
    {
        _dbContext = dbContext;
        _stagingMediaStorage = stagingMediaStorage;
        _s3Options = s3Options.Value;
        _logger = logger;
    }

    public async Task<CommitStagedBatchResponse> CommitBatchAsync(
        CommitStagedBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.BatchId == Guid.Empty)
        {
            throw new ValidationException("BatchId is required.");
        }

        if (request.Vehicles is null || request.Vehicles.Count == 0)
        {
            throw new ValidationException("At least one vehicle must be provided to commit.");
        }

        string requiredBatchPrefix = $"{_s3Options.StagingPrefix.Trim('/')}/{request.BatchId}/";
        int maxValidYear = DateTime.UtcNow.Year + 1;

        // 1. Re-validate all submitted vehicles & staged image keys upfront before promoting anything to S3
        foreach (CommitStagedVehicleItem item in request.Vehicles)
        {
            ValidateCommitCandidate(item, requiredBatchPrefix, maxValidYear);
        }

        // 2. Load existing normalized VIN / stock numbers for duplicate detection
        List<string> dbVins = await _dbContext.Vehicles
            .AsNoTracking()
            .Where(v => v.VinOrStockNumber != null && v.VinOrStockNumber != "")
            .Select(v => v.VinOrStockNumber!)
            .ToListAsync(cancellationToken);

        var knownVins = new HashSet<string>(
            dbVins.Select(v => v.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var warnings = new List<string>();
        var createdVehicleIds = new List<Guid>();
        var promotedKeys = new List<string>();
        var entitiesToPersist = new List<Vehicle>();
        int skippedCount = 0;

        DateTime utcNow = DateTime.UtcNow;

        try
        {
            foreach (CommitStagedVehicleItem item in request.Vehicles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? normalizedVin = string.IsNullOrWhiteSpace(item.VinOrStockNumber)
                    ? null
                    : item.VinOrStockNumber.Trim();

                if (normalizedVin is not null && !knownVins.Add(normalizedVin))
                {
                    skippedCount++;
                    warnings.Add(
                        $"Skipped duplicate VIN/StockNumber '{normalizedVin}' for {item.Make?.Trim()} {item.Model?.Trim()}.");
                    continue;
                }

                Guid vehicleId = Guid.NewGuid();
                string metadataJson = ResolveMetadataJson(item);

                var vehicle = new Vehicle
                {
                    Id = vehicleId,
                    Make = item.Make!.Trim(),
                    Model = item.Model!.Trim(),
                    Variant = item.Variant!.Trim(),
                    Year = item.Year!.Value,
                    VinOrStockNumber = normalizedVin,
                    KmRan = item.KmRan,
                    FuelType = string.IsNullOrWhiteSpace(item.FuelType) ? null : item.FuelType.Trim(),
                    Transmission = string.IsNullOrWhiteSpace(item.Transmission) ? null : item.Transmission.Trim(),
                    AskingPrice = item.AskingPrice,
                    Description = string.IsNullOrWhiteSpace(item.Description) ? null : item.Description.Trim(),
                    MetadataJson = metadataJson,
                    CreatedAt = utcNow,
                    UpdatedAt = utcNow
                };

                List<CommitStagedImageItem> orderedImages = item.ResolveImages()
                    .Select((img, idx) => (Image: img, OriginalIndex: idx))
                    .OrderByDescending(x => x.Image.IsPrimary)
                    .ThenBy(x => x.Image.DisplayOrder > 0 ? x.Image.DisplayOrder : x.OriginalIndex + 1)
                    .ThenBy(x => x.OriginalIndex)
                    .Select(x => x.Image)
                    .ToList();

                for (int i = 0; i < orderedImages.Count; i++)
                {
                    CommitStagedImageItem stagedImg = orderedImages[i];
                    int displayOrder = i + 1;
                    bool isPrimary = displayOrder == 1;

                    PromotedS3ObjectResult promoted = await _stagingMediaStorage.PromoteStagedImageAsync(
                        stagedImg.StagingKey,
                        vehicleId,
                        displayOrder,
                        cancellationToken);

                    promotedKeys.Add(promoted.PermKey);

                    string contentType = !string.IsNullOrWhiteSpace(stagedImg.ContentType)
                        ? stagedImg.ContentType.Trim()
                        : InferContentTypeFromKey(promoted.PermKey);

                    string format = InferFormat(contentType, promoted.PermKey);
                    int width = stagedImg.Width > 0 ? stagedImg.Width : 1;
                    int height = stagedImg.Height > 0 ? stagedImg.Height : 1;
                    long fileSize = stagedImg.SizeBytes > 0 ? stagedImg.SizeBytes : 1;
                    string sha256 = NormalizeOrComputeSha256(stagedImg.Sha256, promoted.PermKey);

                    var imageEntity = new VehicleImageEntity
                    {
                        Id = Guid.NewGuid(),
                        VehicleId = vehicleId,
                        SourceUrl = Truncate(stagedImg.StagingKey, 2048),
                        FinalSourceUrl = Truncate(promoted.PermUrl, 2048),
                        StorageKey = Truncate(promoted.PermKey, 500),
                        ExternalUrl = Truncate(promoted.PermUrl, 2048),
                        DisplayOrder = displayOrder,
                        IsPrimary = isPrimary,
                        ContentType = Truncate(contentType, 100),
                        FileSize = fileSize,
                        Width = width,
                        Height = height,
                        TotalPixels = (long)width * height,
                        OriginalFileName = Truncate(Path.GetFileName(stagedImg.StagingKey), 255),
                        Format = Truncate(format, 20),
                        RetrievalStrategy = "S3StagingPromotion",
                        Status = ImageStatus.Completed,
                        FailureReason = null,
                        Sha256 = sha256,
                        CreatedAt = utcNow,
                        UpdatedAt = utcNow,
                        Vehicle = vehicle
                    };

                    vehicle.Images.Add(imageEntity);
                }

                entitiesToPersist.Add(vehicle);
                createdVehicleIds.Add(vehicleId);
            }

            if (entitiesToPersist.Count > 0)
            {
                await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
                _dbContext.Vehicles.AddRange(entitiesToPersist);
                await _dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            await _stagingMediaStorage.DeletePromotedKeysAsync(promotedKeys, CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is not ValidationException && ex is not ImageIngestionException)
        {
            _logger.LogError(
                ex,
                "Phase 5 database commit failed for batch {BatchId}. Rolling back {Count} promoted S3 object(s).",
                request.BatchId,
                promotedKeys.Count);

            await _stagingMediaStorage.DeletePromotedKeysAsync(promotedKeys, CancellationToken.None);

            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to persist committed vehicles cleanly; promoted S3 objects were rolled back.",
                ex);
        }
        catch
        {
            await _stagingMediaStorage.DeletePromotedKeysAsync(promotedKeys, CancellationToken.None);
            throw;
        }

        // 3. Purge staging/{batchId}/ immediately after commit succeeds
        try
        {
            await _stagingMediaStorage.DeleteBatchStagingAsync(request.BatchId, cancellationToken);
        }
        catch (Exception cleanupEx)
        {
            _logger.LogWarning(
                cleanupEx,
                "Post-commit staging cleanup failed for batch {BatchId}; S3 lifecycle rule will expire temporary files.",
                request.BatchId);
            warnings.Add($"Staging prefix cleanup deferred for batch {request.BatchId}.");
        }

        return new CommitStagedBatchResponse(
            BatchId: request.BatchId,
            CommittedCount: createdVehicleIds.Count,
            SkippedCount: skippedCount,
            CreatedVehicleIds: createdVehicleIds,
            Warnings: warnings);
    }

    private static void ValidateCommitCandidate(
        CommitStagedVehicleItem item,
        string requiredBatchPrefix,
        int maxValidYear)
    {
        if (string.IsNullOrWhiteSpace(item.Make) ||
            string.IsNullOrWhiteSpace(item.Model) ||
            string.IsNullOrWhiteSpace(item.Variant) ||
            !item.Year.HasValue ||
            item.Year.Value < 1900 ||
            item.Year.Value > maxValidYear)
        {
            throw new ValidationException(
                $"Vehicle '{item.CandidateId ?? item.Make ?? "unknown"}' is missing valid mandatory fields (Make, Model, Variant, Year 1900..{maxValidYear}).");
        }

        List<CommitStagedImageItem> images = item.ResolveImages();
        if (images.Count == 0)
        {
            throw new ValidationException(
                $"Vehicle '{item.Make} {item.Model}' must include at least one staged image.");
        }

        foreach (CommitStagedImageItem img in images)
        {
            if (string.IsNullOrWhiteSpace(img.StagingKey) ||
                !img.StagingKey.StartsWith(requiredBatchPrefix, StringComparison.Ordinal) ||
                img.StagingKey.Contains("..", StringComparison.Ordinal) ||
                img.StagingKey.Contains('\\', StringComparison.Ordinal))
            {
                throw new ValidationException(
                    $"Image StagingKey '{img.StagingKey}' does not belong to staging batch prefix '{requiredBatchPrefix}'.");
            }
        }
    }

    private static string ResolveMetadataJson(CommitStagedVehicleItem item)
    {
        if (item.Metadata is { Count: > 0 })
        {
            return JsonSerializer.Serialize(item.Metadata);
        }

        if (!string.IsNullOrWhiteSpace(item.MetadataJson))
        {
            return item.MetadataJson.Trim();
        }

        return "{}";
    }

    private static string InferContentTypeFromKey(string key) =>
        Path.GetExtension(key).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "image/jpeg"
        };

    private static string InferFormat(string contentType, string key)
    {
        if (contentType.Contains("png", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            return "Png";
        }
        if (contentType.Contains("webp", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
        {
            return "WebP";
        }
        return "Jpeg";
    }

    private static string NormalizeOrComputeSha256(string? candidateSha256, string fallbackInput)
    {
        if (!string.IsNullOrWhiteSpace(candidateSha256))
        {
            string trimmed = candidateSha256.Trim().ToLowerInvariant();
            if (trimmed.Length == 64)
            {
                return trimmed;
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fallbackInput)));
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
