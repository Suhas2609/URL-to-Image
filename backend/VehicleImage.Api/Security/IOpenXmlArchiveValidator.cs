namespace VehicleImage.Api.Security;

public interface IOpenXmlArchiveValidator
{
    void Validate(Stream workbookStream, string? sourceName = null);
}
