using Microsoft.EntityFrameworkCore;
using VehicleImage.Api.Data;
using VehicleImage.Api.DTOs;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Entities;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Models;
using VehicleImage.Api.Storage;
using VehicleImageEntity = VehicleImage.Api.Entities.VehicleImage;

namespace VehicleImage.Api.Services;

public sealed class VehicleService : IVehicleService
{
    private const int MaxPageSize = 100;

    private readonly ApplicationDbContext _dbContext;
    private readonly IImageIngestionService _ingestionService;
    private readonly IImageStorage _imageStorage;
    private readonly ILogger<VehicleService> _logger;

    public VehicleService(
        ApplicationDbContext dbContext,
        IImageIngestionService ingestionService,
        IImageStorage imageStorage,
        ILogger<VehicleService> logger)
    {
        _dbContext = dbContext;
        _ingestionService = ingestionService;
        _imageStorage = imageStorage;
        _logger = logger;
    }

    public async Task<ImageSubmissionResponse> CreateAsync(
        CreateVehicleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IReadOnlyList<string> sourceUrls = request.GetNormalizedSourceUrls();
        MultiImageIngestionResult ingestionResult = await _ingestionService.IngestMultipleAsync(
            sourceUrls,
            cancellationToken);

        DateTime utcNow = DateTime.UtcNow;
        var vehicle = new Vehicle
        {
            Id = Guid.NewGuid(),
            Make = request.Make.Trim(),
            Model = request.Model.Trim(),
            Variant = string.IsNullOrWhiteSpace(request.Variant) ? null : request.Variant.Trim(),
            Year = request.Year,
            CreatedAt = utcNow,
            UpdatedAt = utcNow
        };

        var createdImageEntities = new List<VehicleImageEntity>(ingestionResult.Succeeded.Count);
        foreach (IngestedImage ingested in ingestionResult.Succeeded)
        {
            VehicleImageEntity entity = CreateVehicleImage(vehicle, ingested, utcNow);
            vehicle.Images.Add(entity);
            createdImageEntities.Add(entity);
        }

        try
        {
            _dbContext.Vehicles.Add(vehicle);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await CompensateFilesDeleteAsync(ingestionResult.Succeeded.Select(i => i.StorageKey));
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Database persistence failed while creating vehicle. Executing compensating delete for {Count} storage key(s).",
                ingestionResult.Succeeded.Count);

            await CompensateFilesDeleteAsync(ingestionResult.Succeeded.Select(i => i.StorageKey));

            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to save the vehicle and image record(s) to the database.",
                ex);
        }

        List<VehicleImageItemResponse> orderedImages = OrderImagesByResolution(createdImageEntities)
            .Select(MapImageItem)
            .ToList();
        VehicleImageItemResponse primary = orderedImages[0];

        return new ImageSubmissionResponse(
            VehicleId: vehicle.Id,
            ImageId: primary.Id,
            Status: primary.Status,
            ImageUrl: primary.ImageUrl,
            SubmittedSourceCount: ingestionResult.SubmittedSourceCount,
            TotalDiscovered: ingestionResult.TotalDiscovered,
            SuccessfulCount: ingestionResult.Succeeded.Count,
            FailedCount: ingestionResult.Failed.Count,
            SkippedCount: ingestionResult.Skipped.Count,
            Images: orderedImages,
            Failures: MapOutcomes(ingestionResult.Failed),
            Skipped: MapOutcomes(ingestionResult.Skipped));
    }

    public async Task<AddVehicleImagesResponse> AddImagesAsync(
        Guid vehicleId,
        AddVehicleImagesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        bool exists = await _dbContext.Vehicles
            .AsNoTracking()
            .AnyAsync(v => v.Id == vehicleId, cancellationToken);

        if (!exists)
        {
            throw ResourceNotFoundException.Vehicle(vehicleId);
        }

        IReadOnlyList<string> sourceUrls = request.GetNormalizedSourceUrls();
        MultiImageIngestionResult ingestionResult = await _ingestionService.IngestMultipleAsync(
            sourceUrls,
            cancellationToken);

        var addedEntities = new List<VehicleImageEntity>(ingestionResult.Succeeded.Count);
        Vehicle? updatedVehicle = null;
        bool commitAttempted = false;

        try
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

            var vehicle = await _dbContext.Vehicles
                .Include(v => v.Images)
                .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

            if (vehicle is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await CompensateFilesDeleteAsync(ingestionResult.Succeeded.Select(i => i.StorageKey));
                throw ResourceNotFoundException.Vehicle(vehicleId);
            }

            DateTime utcNow = DateTime.UtcNow;
            vehicle.UpdatedAt = utcNow;

            foreach (IngestedImage ingested in ingestionResult.Succeeded)
            {
                VehicleImageEntity entity = CreateVehicleImage(vehicle, ingested, utcNow);
                _dbContext.VehicleImages.Add(entity);
                addedEntities.Add(entity);
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            commitAttempted = true;
            await transaction.CommitAsync(cancellationToken);
            updatedVehicle = vehicle;
        }
        catch (ResourceNotFoundException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (!commitAttempted)
            {
                await CompensateFilesDeleteAsync(ingestionResult.Succeeded.Select(i => i.StorageKey));
            }

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Database persistence failed while adding images to VehicleId={VehicleId}.",
                vehicleId);

            if (!commitAttempted)
            {
                await CompensateFilesDeleteAsync(ingestionResult.Succeeded.Select(i => i.StorageKey));
            }

            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to save the added vehicle image(s) to the database.",
                ex);
        }

        List<VehicleImageItemResponse> addedItems = OrderImagesByResolution(addedEntities)
            .Select(MapImageItem)
            .ToList();

        return new AddVehicleImagesResponse(
            Vehicle: MapToResponse(updatedVehicle),
            SubmittedSourceCount: ingestionResult.SubmittedSourceCount,
            TotalDiscovered: ingestionResult.TotalDiscovered,
            SuccessfulCount: ingestionResult.Succeeded.Count,
            FailedCount: ingestionResult.Failed.Count,
            SkippedCount: ingestionResult.Skipped.Count,
            AddedImages: addedItems,
            Failures: MapOutcomes(ingestionResult.Failed),
            Skipped: MapOutcomes(ingestionResult.Skipped));
    }

    public async Task<ImageSubmissionResponse> ReplaceImageAsync(
        Guid vehicleId,
        ReplaceVehicleImageRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var snapshot = await _dbContext.Vehicles
            .AsNoTracking()
            .Include(v => v.Images)
            .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

        if (snapshot is null)
        {
            throw ResourceNotFoundException.Vehicle(vehicleId);
        }

        VehicleImageEntity? primaryImage = OrderImagesByResolution(snapshot.Images).FirstOrDefault();
        if (primaryImage is not null)
        {
            return await ReplaceImageAsync(vehicleId, primaryImage.Id, request, cancellationToken);
        }

        // Fallback when vehicle currently has 0 images: ingest and add one image
        IngestedImage ingested = await _ingestionService.IngestAsync(request.ImageUrl, cancellationToken);
        bool commitAttempted = false;
        try
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

            var vehicle = await _dbContext.Vehicles
                .Include(v => v.Images)
                .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

            if (vehicle is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await CompensateFileDeleteAsync(ingested.StorageKey);
                throw ResourceNotFoundException.Vehicle(vehicleId);
            }

            if (vehicle.Images.Count > 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await CompensateFileDeleteAsync(ingested.StorageKey);
                throw new ConcurrentUpdateException();
            }

            DateTime utcNow = DateTime.UtcNow;
            var newImage = CreateVehicleImage(vehicle, ingested, utcNow);
            vehicle.UpdatedAt = utcNow;
            _dbContext.VehicleImages.Add(newImage);

            await _dbContext.SaveChangesAsync(cancellationToken);
            commitAttempted = true;
            await transaction.CommitAsync(cancellationToken);
        }
        catch (ResourceNotFoundException)
        {
            throw;
        }
        catch (ConcurrentUpdateException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (!commitAttempted)
            {
                await CompensateFileDeleteAsync(ingested.StorageKey);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (!commitAttempted)
            {
                await CompensateFileDeleteAsync(ingested.StorageKey);
            }

            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to update the vehicle image reference in the database.",
                ex);
        }

        return new ImageSubmissionResponse(
            VehicleId: vehicleId,
            ImageId: ingested.ImageId,
            Status: ImageStatus.Completed.ToString(),
            ImageUrl: BuildInternalImageUrl(ingested.ImageId));
    }

    public async Task<ImageSubmissionResponse> ReplaceImageAsync(
        Guid vehicleId,
        Guid imageId,
        ReplaceVehicleImageRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 1. Verify vehicle and target image exist before any network activity
        var initialSnapshot = await _dbContext.Vehicles
            .AsNoTracking()
            .Include(v => v.Images)
            .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

        if (initialSnapshot is null)
        {
            throw ResourceNotFoundException.Vehicle(vehicleId);
        }

        VehicleImageEntity? targetSnapshot = initialSnapshot.Images.FirstOrDefault(i => i.Id == imageId);
        if (targetSnapshot is null)
        {
            throw ResourceNotFoundException.Image(imageId);
        }

        string previousStorageKey = targetSnapshot.StorageKey;

        // 2, 3. Retrieve, validate, and store the new image under a new unique storage key.
        IngestedImage ingested = await _ingestionService.IngestAsync(request.ImageUrl, cancellationToken);

        // 4, 5. Update the database reference in a transaction.
        bool commitAttempted = false;
        try
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

            var vehicle = await _dbContext.Vehicles
                .Include(v => v.Images)
                .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

            if (vehicle is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await CompensateFileDeleteAsync(ingested.StorageKey);
                throw ResourceNotFoundException.Vehicle(vehicleId);
            }

            VehicleImageEntity? currentTarget = vehicle.Images.FirstOrDefault(i => i.Id == imageId);
            if (currentTarget is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await CompensateFileDeleteAsync(ingested.StorageKey);
                throw new ConcurrentUpdateException();
            }

            _dbContext.VehicleImages.Remove(currentTarget);

            DateTime utcNow = DateTime.UtcNow;
            var newImage = CreateVehicleImage(vehicle, ingested, utcNow);

            vehicle.UpdatedAt = utcNow;
            _dbContext.VehicleImages.Add(newImage);

            await _dbContext.SaveChangesAsync(cancellationToken);
            commitAttempted = true;
            await transaction.CommitAsync(cancellationToken);
        }
        catch (ResourceNotFoundException)
        {
            throw;
        }
        catch (ConcurrentUpdateException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (!commitAttempted)
            {
                await CompensateFileDeleteAsync(ingested.StorageKey);
            }

            throw;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Concurrent update detected while replacing ImageId={ImageId} for VehicleId={VehicleId}", imageId, vehicleId);
            if (!commitAttempted)
            {
                await CompensateFileDeleteAsync(ingested.StorageKey);
            }

            throw new ConcurrentUpdateException();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Database persistence failed during image replacement for VehicleId={VehicleId}, ImageId={ImageId}. New storage key {NewStorageKey} may be retained if commit outcome is uncertain.",
                vehicleId,
                imageId,
                ingested.StorageKey);

            if (!commitAttempted)
            {
                await CompensateFileDeleteAsync(ingested.StorageKey);
            }

            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to update the vehicle image reference in the database.",
                ex);
        }

        // 6. Delete old physical file only after DB commit succeeds
        if (!string.IsNullOrWhiteSpace(previousStorageKey) &&
            !string.Equals(previousStorageKey, ingested.StorageKey, StringComparison.Ordinal))
        {
            try
            {
                await _imageStorage.DeleteAsync(previousStorageKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Orphaned file warning: failed to delete superseded storage key {OldStorageKey} after replacing ImageId={ImageId} for VehicleId={VehicleId}.",
                    previousStorageKey,
                    imageId,
                    vehicleId);
            }
        }

        return new ImageSubmissionResponse(
            VehicleId: vehicleId,
            ImageId: ingested.ImageId,
            Status: ImageStatus.Completed.ToString(),
            ImageUrl: BuildInternalImageUrl(ingested.ImageId));
    }

    public async Task<VehicleResponse> DeleteImageAsync(
        Guid vehicleId,
        Guid imageId,
        CancellationToken cancellationToken = default)
    {
        var vehicle = await _dbContext.Vehicles
            .Include(v => v.Images)
            .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

        if (vehicle is null)
        {
            throw ResourceNotFoundException.Vehicle(vehicleId);
        }

        VehicleImageEntity? target = vehicle.Images.FirstOrDefault(i => i.Id == imageId);
        if (target is null)
        {
            throw ResourceNotFoundException.Image(imageId);
        }

        string storageKeyToDelete = target.StorageKey;

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            _dbContext.VehicleImages.Remove(target);
            vehicle.Images.Remove(target);
            vehicle.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Concurrent update detected while deleting ImageId={ImageId} for VehicleId={VehicleId}", imageId, vehicleId);
            throw new ConcurrentUpdateException();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Database persistence failed while deleting ImageId={ImageId} for VehicleId={VehicleId}.", imageId, vehicleId);
            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to delete the vehicle image record from the database.",
                ex);
        }

        // Delete physical file only after DB commit succeeds
        if (!string.IsNullOrWhiteSpace(storageKeyToDelete))
        {
            try
            {
                await _imageStorage.DeleteAsync(storageKeyToDelete, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Orphaned file warning: failed to delete storage key {StorageKey} after deleting ImageId={ImageId} for VehicleId={VehicleId}.",
                    storageKeyToDelete,
                    imageId,
                    vehicleId);
            }
        }

        return MapToResponse(vehicle);
    }

    public async Task DeleteVehicleAsync(
        Guid vehicleId,
        CancellationToken cancellationToken = default)
    {
        var vehicle = await _dbContext.Vehicles
            .Include(v => v.Images)
            .FirstOrDefaultAsync(v => v.Id == vehicleId, cancellationToken);

        if (vehicle is null)
        {
            throw ResourceNotFoundException.Vehicle(vehicleId);
        }

        List<string> storageKeysToDelete = vehicle.Images
            .Select(i => i.StorageKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToList();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (vehicle.Images.Count > 0)
            {
                _dbContext.VehicleImages.RemoveRange(vehicle.Images);
            }

            _dbContext.Vehicles.Remove(vehicle);
            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Concurrent update detected while deleting VehicleId={VehicleId}", vehicleId);
            throw new ConcurrentUpdateException();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Database persistence failed while deleting VehicleId={VehicleId}.", vehicleId);
            throw ImageIngestionException.DatabasePersistenceFailed(
                "Failed to delete the vehicle record from the database.",
                ex);
        }

        foreach (string storageKey in storageKeysToDelete)
        {
            try
            {
                await _imageStorage.DeleteAsync(storageKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Orphaned file alert: failed to delete storage key {StorageKey} after deleting VehicleId={VehicleId}.",
                    storageKey,
                    vehicleId);
            }
        }
    }

    public async Task<PagedResponse<VehicleResponse>> ListAsync(
        int page = 1,
        int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        int normalizedPage = Math.Max(1, page);
        int normalizedPageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var query = _dbContext.Vehicles
            .AsNoTracking()
            .Include(v => v.Images);

        int totalCount = await query.CountAsync(cancellationToken);

        var vehicles = await query
            .OrderByDescending(v => v.CreatedAt)
            .ThenByDescending(v => v.Id)
            .Skip((normalizedPage - 1) * normalizedPageSize)
            .Take(normalizedPageSize)
            .ToListAsync(cancellationToken);

        var items = vehicles.Select(MapToResponse).ToList();

        return new PagedResponse<VehicleResponse>(
            Items: items,
            Page: normalizedPage,
            PageSize: normalizedPageSize,
            TotalCount: totalCount);
    }

    public async Task<VehicleResponse> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var vehicle = await _dbContext.Vehicles
            .AsNoTracking()
            .Include(v => v.Images)
            .FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

        if (vehicle is null)
        {
            throw ResourceNotFoundException.Vehicle(id);
        }

        return MapToResponse(vehicle);
    }

    public static string BuildInternalImageUrl(Guid imageId) => $"/api/images/{imageId}";

    private static IEnumerable<VehicleImageEntity> OrderImagesByResolution(IEnumerable<VehicleImageEntity> images) =>
        images
            .OrderByDescending(i => i.IsPrimary)
            .ThenBy(i => i.DisplayOrder)
            .ThenByDescending(i => i.TotalPixels > 0 ? i.TotalPixels : (long)i.Width * i.Height)
            .ThenByDescending(i => i.Width)
            .ThenByDescending(i => i.Height)
            .ThenBy(i => i.CreatedAt)
            .ThenBy(i => i.Id);

    private static VehicleImageEntity CreateVehicleImage(
        Vehicle vehicle,
        IngestedImage ingested,
        DateTime utcNow)
    {
        return new VehicleImageEntity
        {
            Id = ingested.ImageId,
            VehicleId = vehicle.Id,
            SourceUrl = ingested.SourceUrl,
            FinalSourceUrl = ingested.FinalSourceUrl,
            StorageKey = ingested.StorageKey,
            ContentType = ingested.ContentType,
            FileSize = ingested.FileSize,
            Width = ingested.Width,
            Height = ingested.Height,
            TotalPixels = ingested.TotalPixels > 0 ? ingested.TotalPixels : (long)ingested.Width * ingested.Height,
            OriginalFileName = ingested.OriginalFileName,
            Format = ingested.Format,
            RetrievalStrategy = ingested.RetrievalStrategy,
            Status = ImageStatus.Completed,
            FailureReason = null,
            Sha256 = ingested.Sha256,
            CreatedAt = utcNow,
            UpdatedAt = utcNow,
            Vehicle = vehicle
        };
    }

    private static VehicleImageItemResponse MapImageItem(VehicleImageEntity image) =>
        new(
            Id: image.Id,
            ImageUrl: !string.IsNullOrWhiteSpace(image.ExternalUrl)
                ? image.ExternalUrl
                : BuildInternalImageUrl(image.Id),
            Status: image.Status.ToString(),
            ContentType: image.ContentType,
            OriginalFileName: image.OriginalFileName,
            FileSize: image.FileSize,
            Width: image.Width,
            Height: image.Height,
            TotalPixels: image.TotalPixels > 0 ? image.TotalPixels : (long)image.Width * image.Height,
            Format: image.Format,
            RetrievalStrategy: image.RetrievalStrategy,
            CreatedAt: image.CreatedAt,
            UpdatedAt: image.UpdatedAt,
            DisplayOrder: image.DisplayOrder,
            IsPrimary: image.IsPrimary);

    private static IReadOnlyList<ImageIngestionFailureItem> MapOutcomes(IReadOnlyList<IngestionItemOutcome> outcomes) =>
        outcomes.Select(o => new ImageIngestionFailureItem(
            SourceUrl: o.SourceUrl,
            OriginalFileName: o.OriginalFileName,
            ErrorCode: o.ErrorCode,
            ErrorMessage: o.ErrorMessage,
            SkippedDueToLimit: o.SkippedDueToLimit)).ToList();

    private static VehicleResponse MapToResponse(Vehicle vehicle)
    {
        List<VehicleImageItemResponse> orderedImages = OrderImagesByResolution(vehicle.Images)
            .Select(MapImageItem)
            .ToList();

        VehicleImageItemResponse? primary = orderedImages.FirstOrDefault();

        return new VehicleResponse(
            Id: vehicle.Id,
            Make: vehicle.Make,
            Model: vehicle.Model,
            Variant: vehicle.Variant,
            Year: vehicle.Year,
            ImageId: primary?.Id,
            ImageUrl: primary?.ImageUrl,
            ImageStatus: primary?.Status ?? "Empty",
            ContentType: primary?.ContentType,
            FileSize: primary?.FileSize,
            Width: primary?.Width,
            Height: primary?.Height,
            Format: primary?.Format,
            RetrievalStrategy: primary?.RetrievalStrategy,
            CreatedAt: vehicle.CreatedAt,
            UpdatedAt: vehicle.UpdatedAt,
            Images: orderedImages,
            VinOrStockNumber: vehicle.VinOrStockNumber,
            KmRan: vehicle.KmRan,
            FuelType: vehicle.FuelType,
            Transmission: vehicle.Transmission,
            AskingPrice: vehicle.AskingPrice,
            Description: vehicle.Description,
            MetadataJson: vehicle.MetadataJson);
    }

    private async Task CompensateFilesDeleteAsync(IEnumerable<string> storageKeys)
    {
        foreach (string key in storageKeys)
        {
            await CompensateFileDeleteAsync(key);
        }
    }

    private async Task CompensateFileDeleteAsync(string storageKey)
    {
        try
        {
            await _imageStorage.DeleteAsync(storageKey, CancellationToken.None);
        }
        catch (Exception deleteEx)
        {
            _logger.LogError(
                deleteEx,
                "Orphaned file alert: compensating delete failed for storage key {OrphanStorageKey}. Manual or scheduled reconciliation required.",
                storageKey);
        }
    }
}
