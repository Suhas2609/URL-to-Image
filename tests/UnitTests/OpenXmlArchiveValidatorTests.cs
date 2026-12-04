using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Security;

namespace VehicleImage.UnitTests;

public class OpenXmlArchiveValidatorTests
{
    private static OpenXmlArchiveValidator CreateValidator(WorkbookCleaningOptions? options = null)
        => new(Options.Create(options ?? new WorkbookCleaningOptions()));

    private static MemoryStream BuildZipStream(Action<ZipArchive> populate)
    {
        var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            populate(archive);
        }
        ms.Position = 0;
        return ms;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    [Fact]
    public void Validate_ValidMinimalOpenXmlArchive_SucceedsAndRewindsStream()
    {
        using var ms = BuildZipStream(archive =>
        {
            WriteEntry(archive, "[Content_Types].xml", "<Types/>");
            WriteEntry(archive, "xl/workbook.xml", "<workbook/>");
        });

        // Advance position intentionally to confirm validator resets Position = 0.
        ms.Position = 10;

        OpenXmlArchiveValidator validator = CreateValidator();
        validator.Validate(ms, "catalog.xlsx");

        Assert.Equal(0, ms.Position);
    }

    [Fact]
    public void Validate_NonZipPayload_ThrowsValidationException()
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("Make,Model,Year\nPorsche,911,2025"));

        OpenXmlArchiveValidator validator = CreateValidator();
        Assert.Throws<ValidationException>(() => validator.Validate(ms, "fake.xlsx"));
    }

    [Fact]
    public void Validate_CorruptedZipWithMagicBytes_ThrowsValidationException()
    {
        using var ms = new MemoryStream([0x50, 0x4B, 0x03, 0x04, 0xFF, 0xFE, 0x00, 0x01]);

        OpenXmlArchiveValidator validator = CreateValidator();
        Assert.Throws<ValidationException>(() => validator.Validate(ms, "corrupt.xlsx"));
    }

    [Theory]
    [InlineData("[Content_Types].xml")]
    [InlineData("xl/workbook.xml")]
    public void Validate_ZipMissingRequiredOpenXmlEntry_ThrowsValidationException(string singleEntryToInclude)
    {
        using var ms = BuildZipStream(archive =>
        {
            WriteEntry(archive, singleEntryToInclude, "<xml/>");
        });

        OpenXmlArchiveValidator validator = CreateValidator();
        var ex = Assert.Throws<ValidationException>(() => validator.Validate(ms, "incomplete.xlsx"));
        Assert.Contains("missing required OpenXML entries", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_ExceedsMaxUncompressedBytes_ThrowsValidationException()
    {
        using var ms = BuildZipStream(archive =>
        {
            WriteEntry(archive, "[Content_Types].xml", "<Types/>");
            WriteEntry(archive, "xl/workbook.xml", "<workbook/>");
            WriteEntry(archive, "xl/worksheets/sheet1.xml", new string('A', 20_000));
        });

        OpenXmlArchiveValidator validator = CreateValidator(new WorkbookCleaningOptions
        {
            MaxUncompressedBytes = 10_000,
            MaxExpansionRatio = 100.0
        });

        var ex = Assert.Throws<ValidationException>(() => validator.Validate(ms, "oversize.xlsx"));
        Assert.Contains("uncompressed size", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_ExceedsMaxExpansionRatio_ThrowsValidationException()
    {
        // Highly compressible payload (500 KB of '0') compresses to ~1 KB => ratio > 20x
        using var ms = BuildZipStream(archive =>
        {
            WriteEntry(archive, "[Content_Types].xml", "<Types/>");
            WriteEntry(archive, "xl/workbook.xml", "<workbook/>");
            WriteEntry(archive, "xl/worksheets/sheet1.xml", new string('0', 500_000));
        });

        OpenXmlArchiveValidator validator = CreateValidator(new WorkbookCleaningOptions
        {
            MaxUncompressedBytes = 52_428_800,
            MaxExpansionRatio = 20.0
        });

        var ex = Assert.Throws<ValidationException>(() => validator.Validate(ms, "bomb.xlsx"));
        Assert.Contains("expansion ratio", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
