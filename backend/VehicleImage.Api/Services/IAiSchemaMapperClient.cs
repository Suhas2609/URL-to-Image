using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public interface IAiSchemaMapperClient
{
    Task<ColumnMappingResult> MapColumnsAsync(
        IReadOnlyList<string> headers,
        IReadOnlyList<Dictionary<string, string>> sampleRows,
        CancellationToken cancellationToken = default);
}
