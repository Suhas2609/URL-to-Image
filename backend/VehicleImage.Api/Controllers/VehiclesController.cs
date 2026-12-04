using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;
using VehicleImage.Api.Services;
using VehicleImage.Api.Storage;

namespace VehicleImage.Api.Controllers;

[ApiController]
[Route("api/vehicles")]
public sealed class VehiclesController : ControllerBase
{
    // Multipart framing overhead allowed on top of the largest permitted CSV file.
    private const long ImportRequestSizeLimit = BulkImportOptions.AbsoluteMaxFileBytes + 64 * 1024;
    private const long IngressRequestSizeLimit = IngressOptions.AbsoluteMaxBatchBytes + 1024 * 1024;

    private readonly IVehicleService _vehicleService;
    private readonly IVehicleImportService _importService;
    private readonly IIngressSourceResolver _ingressResolver;
    private readonly IWorkbookCleanerService _workbookCleaner;
    private readonly IAiSchemaMapperClient _aiSchemaMapper;
    private readonly IVehicleRowGrouperService _rowGrouper;
    private readonly IAiDescriptionClient _aiDescriptionClient;
    private readonly IPhase3StagingOrchestrator _stagingOrchestrator;
    private readonly IStagingMediaStorage _stagingMediaStorage;
    private readonly IPhase5CommitService _commitService;
    private readonly IVehicleExportService _exportService;

    public VehiclesController(
        IVehicleService vehicleService,
        IVehicleImportService importService,
        IIngressSourceResolver ingressResolver,
        IWorkbookCleanerService workbookCleaner,
        IAiSchemaMapperClient aiSchemaMapper,
        IVehicleRowGrouperService rowGrouper,
        IAiDescriptionClient aiDescriptionClient,
        IPhase3StagingOrchestrator stagingOrchestrator,
        IStagingMediaStorage stagingMediaStorage,
        IPhase5CommitService commitService,
        IVehicleExportService exportService)
    {
        _vehicleService = vehicleService;
        _importService = importService;
        _ingressResolver = ingressResolver;
        _workbookCleaner = workbookCleaner;
        _aiSchemaMapper = aiSchemaMapper;
        _rowGrouper = rowGrouper;
        _aiDescriptionClient = aiDescriptionClient;
        _stagingOrchestrator = stagingOrchestrator;
        _stagingMediaStorage = stagingMediaStorage;
        _commitService = commitService;
        _exportService = exportService;
    }

    [HttpPost]
    [ProducesResponseType(typeof(ImageSubmissionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ImageSubmissionResponse>> Create(
        [FromBody] CreateVehicleRequest request,
        CancellationToken cancellationToken)
    {
        ImageSubmissionResponse result = await _vehicleService.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = result.VehicleId }, result);
    }

    /// <summary>
    /// Phase 0 unified multi-source ingress endpoint accepting local .xlsx/image files and/or
    /// public Google Sheets, Google Drive file/folder, and direct/HTML URLs.
    /// Rejects .csv and .xls files with 400 Bad Request.
    /// </summary>
    [HttpPost("import/ingress")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(IngressRequestSizeLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = IngressRequestSizeLimit)]
    [ProducesResponseType(typeof(IngressBatchResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IngressBatchResponse>> Ingress(
        [FromForm] List<IFormFile>? files,
        [FromForm] List<string>? sourceUrls,
        CancellationToken cancellationToken)
    {
        await using var batch = await _ingressResolver.ResolveAsync(files, sourceUrls, cancellationToken);

        var response = new IngressBatchResponse(
            BatchId: batch.BatchId,
            WorkbookCount: batch.WorkbookStreams.Count,
            ImageCount: batch.ImageStreams.Count,
            ExternalImageUrlCount: batch.ExternalImageUrls.Count,
            Workbooks: batch.WorkbookStreams
                .Select(w => new IngressFileMetadataItem(w.FileName, w.ContentType, w.FileSize, w.SourceKind, w.SourceReference))
                .ToList(),
            Images: batch.ImageStreams
                .Select(i => new IngressFileMetadataItem(i.FileName, i.ContentType, i.FileSize, i.SourceKind, i.SourceReference))
                .ToList(),
            ExternalImageUrls: batch.ExternalImageUrls,
            SourceWarnings: batch.SourceWarnings);

        return Ok(response);
    }

    /// <summary>
    /// Phase 1 endpoint: runs Phase 0 ingress resolution followed by OpenXML archive security validation,
    /// worksheet/cell cleaning, and diverse sample extraction without dumping all raw rows over HTTP.
    /// </summary>
    [HttpPost("import/clean")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(IngressRequestSizeLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = IngressRequestSizeLimit)]
    [ProducesResponseType(typeof(WorkbookCleanPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<WorkbookCleanPreviewResponse>> CleanWorkbooks(
        [FromForm] List<IFormFile>? files,
        [FromForm] List<string>? sourceUrls,
        CancellationToken cancellationToken)
    {
        await using var ingressBatch = await _ingressResolver.ResolveAsync(files, sourceUrls, cancellationToken);
        await using var cleanedBatch = await _workbookCleaner.CleanWorkbooksAsync(ingressBatch, cancellationToken);

        var response = new WorkbookCleanPreviewResponse(
            BatchId: cleanedBatch.BatchId,
            WorkbookCount: cleanedBatch.Workbooks.Count,
            ImageCount: cleanedBatch.ImageStreams.Count,
            ExternalImageUrlCount: cleanedBatch.ExternalImageUrls.Count,
            Workbooks: cleanedBatch.Workbooks
                .Select(w => new CleanedWorkbookPreviewItem(
                    w.SourceName,
                    w.WorksheetName,
                    w.Headers,
                    w.TotalDataRows,
                    w.SampleRows))
                .ToList(),
            Images: cleanedBatch.ImageStreams
                .Select(i => new IngressFileMetadataItem(i.FileName, i.ContentType, i.FileSize, i.SourceKind, i.SourceReference))
                .ToList(),
            ExternalImageUrls: cleanedBatch.ExternalImageUrls,
            SourceWarnings: cleanedBatch.SourceWarnings);

        return Ok(response);
    }

    /// <summary>
    /// Phase 2 endpoint: runs Phase 0 ingress -> Phase 1 cleaning -> Phase 2 AI column mapping
    /// -> deterministic row grouping and mandatory-field quarantine preview.
    /// </summary>
    [HttpPost("import/map-preview")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(IngressRequestSizeLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = IngressRequestSizeLimit)]
    [ProducesResponseType(typeof(MapPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MapPreviewResponse>> MapPreview(
        [FromForm] List<IFormFile>? files,
        [FromForm] List<string>? sourceUrls,
        CancellationToken cancellationToken)
    {
        await using var ingressBatch = await _ingressResolver.ResolveAsync(files, sourceUrls, cancellationToken);
        await using var cleanedBatch = await _workbookCleaner.CleanWorkbooksAsync(ingressBatch, cancellationToken);

        var allVehicles = new List<MappedVehicleCandidate>();
        ColumnMappingResult? primaryMapping = null;

        foreach (CleanedWorkbookDto workbook in cleanedBatch.Workbooks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ColumnMappingResult mapping = await _aiSchemaMapper.MapColumnsAsync(
                workbook.Headers,
                workbook.SampleRows,
                cancellationToken);

            primaryMapping ??= mapping;
            List<MappedVehicleCandidate> grouped = _rowGrouper.GroupRows(workbook, mapping);
            allVehicles.AddRange(grouped);
        }

        int readyCount = allVehicles.Count(v => string.Equals(v.ValidationStatus, "Ready", StringComparison.Ordinal));
        int needsAttentionCount = allVehicles.Count - readyCount;

        var response = new MapPreviewResponse(
            BatchId: cleanedBatch.BatchId,
            TotalVehicles: allVehicles.Count,
            ReadyCount: readyCount,
            NeedsAttentionCount: needsAttentionCount,
            ColumnMapping: primaryMapping,
            Vehicles: allVehicles,
            SourceWarnings: cleanedBatch.SourceWarnings);

        return Ok(response);
    }

    /// <summary>
    /// Phase 3 endpoint: runs Phase 0 -> Phase 1 -> Phase 2 -> Phase 3 concurrently
    /// (AI description enrichment + SSRF-guarded image download/validation/S3 staging).
    /// </summary>
    [HttpPost("import/stage")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(IngressRequestSizeLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = IngressRequestSizeLimit)]
    [ProducesResponseType(typeof(StagedBatchResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<StagedBatchResponse>> StageBatch(
        [FromForm] List<IFormFile>? files,
        [FromForm] List<string>? sourceUrls,
        CancellationToken cancellationToken)
    {
        await using var ingressBatch = await _ingressResolver.ResolveAsync(files, sourceUrls, cancellationToken);
        await using var cleanedBatch = await _workbookCleaner.CleanWorkbooksAsync(ingressBatch, cancellationToken);

        var allVehicles = new List<MappedVehicleCandidate>();
        ColumnMappingResult? primaryMapping = null;

        foreach (CleanedWorkbookDto workbook in cleanedBatch.Workbooks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ColumnMappingResult mapping = await _aiSchemaMapper.MapColumnsAsync(
                workbook.Headers,
                workbook.SampleRows,
                cancellationToken);

            primaryMapping ??= mapping;
            List<MappedVehicleCandidate> grouped = _rowGrouper.GroupRows(workbook, mapping);
            allVehicles.AddRange(grouped);
        }

        StagedBatchResponse staged = await _stagingOrchestrator.StageBatchAsync(
            cleanedBatch,
            allVehicles,
            primaryMapping,
            cancellationToken);

        return Ok(staged);
    }

    /// <summary>
    /// Regenerates a single vehicle's AI description on demand from edited text specs.
    /// </summary>
    [HttpPost("import/regenerate-description")]
    [ProducesResponseType(typeof(RegenerateDescriptionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<RegenerateDescriptionResponse>> RegenerateDescription(
        [FromBody] RegenerateDescriptionRequest request,
        CancellationToken cancellationToken)
    {
        string candidateId = string.IsNullOrWhiteSpace(request.CandidateId)
            ? "single"
            : request.CandidateId.Trim();

        var input = new VehicleDescriptionInput
        {
            CandidateId = candidateId,
            Make = request.Make,
            Model = request.Model,
            Variant = request.Variant,
            Year = request.Year,
            VinOrStockNumber = request.VinOrStockNumber,
            KmRan = request.KmRan,
            FuelType = request.FuelType,
            Transmission = request.Transmission,
            AskingPrice = request.AskingPrice,
            ExistingDescription = request.ExistingDescription,
            Metadata = request.Metadata ?? []
        };

        IReadOnlyList<VehicleDescriptionOutput> outputs =
            await _aiDescriptionClient.GenerateDescriptionsAsync([input], cancellationToken);

        VehicleDescriptionOutput? match = outputs.FirstOrDefault();
        return Ok(new RegenerateDescriptionResponse(
            CandidateId: candidateId,
            Description: match?.Description ?? request.ExistingDescription ?? string.Empty,
            WasGenerated: match?.WasGenerated ?? false,
            Error: match?.Error));
    }

    /// <summary>
    /// Deletes temporary S3 staging objects for an abandoned or completed batch.
    /// </summary>
    [HttpDelete("import/staging/{batchId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteStagingBatch(Guid batchId, CancellationToken cancellationToken)
    {
        await _stagingMediaStorage.DeleteBatchStagingAsync(batchId, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Phase 5 commit endpoint: promotes Ready staged images in S3, persists vehicles and ordered images atomically,
    /// performs compensating S3 cleanup on failure, and purges staging on success.
    /// </summary>
    [HttpPost("import/commit")]
    [ProducesResponseType(typeof(CommitStagedBatchResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CommitStagedBatchResponse>> CommitStagedBatch(
        [FromBody] CommitStagedBatchRequest request,
        CancellationToken cancellationToken)
    {
        CommitStagedBatchResponse result = await _commitService.CommitBatchAsync(request, cancellationToken);
        return StatusCode(StatusCodes.Status201Created, result);
    }

    /// <summary>
    /// Phase 5 sanitized .xlsx export endpoint supporting optional inventory filters.
    /// </summary>
    [HttpGet("export")]
    [Produces("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ExportVehicles(
        [FromQuery] string? search = null,
        [FromQuery] string? make = null,
        [FromQuery] string? fuelType = null,
        [FromQuery] int? year = null,
        CancellationToken cancellationToken = default)
    {
        var filter = new VehicleExportFilter(search, make, fuelType, year);
        byte[] xlsxBytes = await _exportService.ExportVehiclesXlsxAsync(filter, cancellationToken);
        string fileName = $"vehicles-export-{DateTime.UtcNow:yyyyMMdd-HHmmss}.xlsx";
        return File(
            xlsxBytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    /// <summary>
    /// Imports vehicles from a CSV file (columns: Make, Model, Variant, Year, ImageUrl).
    /// Returns 200 with a per-record result even when some records fail; returns 400 when the
    /// file itself is invalid (missing columns, malformed CSV, too many records, empty file).
    /// </summary>
    [HttpPost("import")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ImportRequestSizeLimit)]
    [RequestFormLimits(MultipartBodyLengthLimit = ImportRequestSizeLimit)]
    [ProducesResponseType(typeof(VehicleImportResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DTOs.Images.ImageFailureResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status415UnsupportedMediaType)]
    public async Task<ActionResult<VehicleImportResponse>> Import(
        IFormFile file,
        CancellationToken cancellationToken)
    {
        VehicleImportResponse result = await _importService.ImportCsvAsync(file, cancellationToken);
        return Ok(result);
    }

    [HttpGet]
    [ProducesResponseType(typeof(PagedResponse<VehicleResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PagedResponse<VehicleResponse>>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100)
        {
            throw new ValidationException("Query parameters 'page' must be >= 1 and 'pageSize' must be between 1 and 100.");
        }

        PagedResponse<VehicleResponse> result = await _vehicleService.ListAsync(page, pageSize, cancellationToken);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(VehicleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<VehicleResponse>> GetById(
        Guid id,
        CancellationToken cancellationToken)
    {
        VehicleResponse vehicle = await _vehicleService.GetAsync(id, cancellationToken);
        return Ok(vehicle);
    }

    [HttpDelete("{vehicleId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteVehicle(
        Guid vehicleId,
        CancellationToken cancellationToken)
    {
        await _vehicleService.DeleteVehicleAsync(vehicleId, cancellationToken);
        return NoContent();
    }

    [HttpPost("{vehicleId:guid}/images")]
    [ProducesResponseType(typeof(AddVehicleImagesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AddVehicleImagesResponse>> AddImages(
        Guid vehicleId,
        [FromBody] AddVehicleImagesRequest request,
        CancellationToken cancellationToken)
    {
        AddVehicleImagesResponse result = await _vehicleService.AddImagesAsync(vehicleId, request, cancellationToken);
        return Ok(result);
    }

    [HttpPut("{vehicleId:guid}/images/{imageId:guid}")]
    [ProducesResponseType(typeof(ImageSubmissionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ImageSubmissionResponse>> ReplaceSpecificImage(
        Guid vehicleId,
        Guid imageId,
        [FromBody] ReplaceVehicleImageRequest request,
        CancellationToken cancellationToken)
    {
        ImageSubmissionResponse result = await _vehicleService.ReplaceImageAsync(vehicleId, imageId, request, cancellationToken);
        return Ok(result);
    }

    [HttpDelete("{vehicleId:guid}/images/{imageId:guid}")]
    [ProducesResponseType(typeof(VehicleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<VehicleResponse>> DeleteImage(
        Guid vehicleId,
        Guid imageId,
        CancellationToken cancellationToken)
    {
        VehicleResponse result = await _vehicleService.DeleteImageAsync(vehicleId, imageId, cancellationToken);
        return Ok(result);
    }

    [HttpPut("{id:guid}/image")]
    [ProducesResponseType(typeof(ImageSubmissionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ImageSubmissionResponse>> ReplaceImage(
        Guid id,
        [FromBody] ReplaceVehicleImageRequest request,
        CancellationToken cancellationToken)
    {
        ImageSubmissionResponse result = await _vehicleService.ReplaceImageAsync(id, request, cancellationToken);
        return Ok(result);
    }
}
