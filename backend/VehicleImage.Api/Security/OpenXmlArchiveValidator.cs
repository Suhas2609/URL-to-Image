using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;

namespace VehicleImage.Api.Security;

public sealed class OpenXmlArchiveValidator : IOpenXmlArchiveValidator
{
    private static readonly byte[] ZipMagicBytes = [0x50, 0x4B, 0x03, 0x04];

    private readonly WorkbookCleaningOptions _options;

    public OpenXmlArchiveValidator(IOptions<WorkbookCleaningOptions> options)
    {
        _options = options.Value;
    }

    public void Validate(Stream workbookStream, string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(workbookStream);

        string displayName = string.IsNullOrWhiteSpace(sourceName) ? "workbook.xlsx" : sourceName;

        if (!workbookStream.CanRead || !workbookStream.CanSeek)
        {
            throw new ValidationException($"Workbook stream '{displayName}' must be readable and seekable.");
        }

        if (workbookStream.Length < ZipMagicBytes.Length)
        {
            throw new ValidationException($"Workbook '{displayName}' is empty or too small to be a valid .xlsx archive.");
        }

        workbookStream.Position = 0;
        Span<byte> header = stackalloc byte[4];
        int bytesRead = workbookStream.Read(header);
        if (bytesRead < ZipMagicBytes.Length || !header.SequenceEqual(ZipMagicBytes))
        {
            throw new ValidationException($"Workbook '{displayName}' does not have a valid ZIP/OpenXML signature.");
        }

        long compressedLength = workbookStream.Length;
        workbookStream.Position = 0;

        bool hasContentTypes = false;
        bool hasWorkbookXml = false;
        long totalUncompressedBytes = 0;

        try
        {
            using var archive = new ZipArchive(workbookStream, ZipArchiveMode.Read, leaveOpen: true);

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalizedName = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.Equals(normalizedName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                {
                    hasContentTypes = true;
                }
                else if (string.Equals(normalizedName, "xl/workbook.xml", StringComparison.OrdinalIgnoreCase))
                {
                    hasWorkbookXml = true;
                }

                if (entry.Length < 0 || entry.Length > _options.MaxUncompressedBytes - totalUncompressedBytes)
                {
                    throw new ValidationException(
                        $"Workbook '{displayName}' exceeds the maximum uncompressed size limit of {_options.MaxUncompressedBytes} bytes.");
                }

                totalUncompressedBytes += entry.Length;

                double expansionRatio = (double)totalUncompressedBytes / compressedLength;
                if (expansionRatio > _options.MaxExpansionRatio)
                {
                    throw new ValidationException(
                        $"Workbook '{displayName}' exceeds the maximum compression expansion ratio of {_options.MaxExpansionRatio:F1}x.");
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw new ValidationException($"Workbook '{displayName}' is corrupted or not a valid OpenXML archive.", ex);
        }

        if (!hasContentTypes || !hasWorkbookXml)
        {
            throw new ValidationException(
                $"Workbook '{displayName}' is missing required OpenXML entries ([Content_Types].xml and xl/workbook.xml).");
        }

        workbookStream.Position = 0;
    }
}
