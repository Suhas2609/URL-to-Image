using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Services;

namespace VehicleImage.Api.Controllers;

[ApiController]
[Route("api/vehicles")]
public sealed class VehiclesController : ControllerBase
{
    // Multipart framing overhead allowed on top of the largest permitted CSV file.
    private const long ImportRequestSizeLimit = BulkImportOptions.AbsoluteMaxFileBytes + 64 * 1024;

    private readonly IVehicleService _vehicleService;
    private readonly IVehicleImportService _importService;

    public VehiclesController(IVehicleService vehicleService, IVehicleImportService importService)
    {
        _vehicleService = vehicleService;
        _importService = importService;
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
