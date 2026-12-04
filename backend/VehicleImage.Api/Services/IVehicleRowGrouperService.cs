using VehicleImage.Api.Models;

namespace VehicleImage.Api.Services;

public interface IVehicleRowGrouperService
{
    List<MappedVehicleCandidate> GroupRows(CleanedWorkbookDto workbook, ColumnMappingResult mapping);
}
