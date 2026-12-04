namespace VehicleImage.Api.Services;

public sealed record VehicleExportFilter(
    string? Search = null,
    string? Make = null,
    string? FuelType = null,
    int? Year = null
);

public interface IVehicleExportService
{
    Task<byte[]> ExportVehiclesXlsxAsync(
        VehicleExportFilter? filter = null,
        CancellationToken cancellationToken = default);
}
