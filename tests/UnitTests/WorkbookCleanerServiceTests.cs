using System.ComponentModel.DataAnnotations;
using ClosedXML.Excel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Models;
using VehicleImage.Api.Security;
using VehicleImage.Api.Services;

namespace VehicleImage.UnitTests;

public class WorkbookCleanerServiceTests
{
    private static WorkbookCleanerService CreateService(WorkbookCleaningOptions? options = null)
    {
        WorkbookCleaningOptions resolvedOptions = options ?? new WorkbookCleaningOptions();
        IOptions<WorkbookCleaningOptions> wrapped = Options.Create(resolvedOptions);
        var validator = new OpenXmlArchiveValidator(wrapped);
        return new WorkbookCleanerService(validator, wrapped, NullLogger<WorkbookCleanerService>.Instance);
    }

    private static MemoryStream SaveWorkbookToStream(XLWorkbook workbook)
    {
        var ms = new MemoryStream();
        workbook.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void CleanWorkbook_SelectsFirstVisibleSheetWithData_SkipsHiddenSheet()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet hidden = wb.Worksheets.Add("HiddenMeta");
        hidden.Cell(1, 1).Value = "SecretCol";
        hidden.Cell(2, 1).Value = "SecretVal";
        hidden.Visibility = XLWorksheetVisibility.Hidden;

        IXLWorksheet emptyVisible = wb.Worksheets.Add("Cover");
        emptyVisible.Visibility = XLWorksheetVisibility.Visible;

        IXLWorksheet inventory = wb.Worksheets.Add("VehicleCatalog");
        inventory.Cell(1, 1).Value = "Make";
        inventory.Cell(1, 2).Value = "Model";
        inventory.Cell(2, 1).Value = "Porsche";
        inventory.Cell(2, 2).Value = "911";

        using MemoryStream ms = SaveWorkbookToStream(wb);
        WorkbookCleanerService service = CreateService();

        CleanedWorkbookDto result = service.CleanWorkbook(ms, "catalog.xlsx");

        Assert.Equal("VehicleCatalog", result.WorksheetName);
        Assert.Single(result.AllCleanedRows);
        Assert.Equal("Porsche", result.AllCleanedRows[0]["Make"]);
    }

    [Fact]
    public void CleanWorkbook_HeaderOnlyOrGhostOnlySheet_ThrowsValidationException()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("OnlyHeaders");
        ws.Cell(1, 1).Value = "Make";
        ws.Cell(1, 2).Value = "Model";
        ws.Cell(2, 1).Value = "N/A";
        ws.Cell(2, 2).Value = "   ";

        using MemoryStream ms = SaveWorkbookToStream(wb);
        WorkbookCleanerService service = CreateService();

        var ex = Assert.Throws<ValidationException>(() => service.CleanWorkbook(ms, "empty-data.xlsx"));
        Assert.Equal("Spreadsheet contains no vehicle data rows.", ex.Message);
    }

    [Fact]
    public void CleanWorkbook_HeaderHygiene_HandlesBlankColumnE_Duplicates_AndInvisibleChars()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
        ws.Cell(1, 1).Value = " \u200BMake\u00A0\n ";
        ws.Cell(1, 2).Value = "Image";
        ws.Cell(1, 3).Value = "Image";
        ws.Cell(1, 4).Value = "image\uFEFF";
        // Col 5 (E) has blank header in Row 1, but has data in Row 2!
        ws.Cell(2, 1).Value = "Audi";
        ws.Cell(2, 2).Value = "https://img.example.com/1.jpg";
        ws.Cell(2, 3).Value = "https://img.example.com/2.jpg";
        ws.Cell(2, 4).Value = "https://img.example.com/3.jpg";
        ws.Cell(2, 5).Value = "S line";

        using MemoryStream ms = SaveWorkbookToStream(wb);
        WorkbookCleanerService service = CreateService();

        CleanedWorkbookDto result = service.CleanWorkbook(ms, "messy-headers.xlsx");

        Assert.Equal(["Make", "Image", "Image_2", "Image_3", "Column_E"], result.Headers);
        Assert.Single(result.AllCleanedRows);
        Assert.Equal("S line", result.AllCleanedRows[0]["Column_E"]);
    }

    [Fact]
    public void CleanWorkbook_CellCleaning_Hyperlinks_Formulas_Numbers_Sentinels_AndUrls()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Vehicles");
        ws.Cell(1, 1).Value = "Make";
        ws.Cell(1, 2).Value = "Model";
        ws.Cell(1, 3).Value = "FullTitle";
        ws.Cell(1, 4).Value = "Year";
        ws.Cell(1, 5).Value = "Price";
        ws.Cell(1, 6).Value = "Notes";
        ws.Cell(1, 7).Value = "PhotoLink";
        ws.Cell(1, 8).Value = "RawUrlWithNumbers";

        // Row 2: Valid messy row
        ws.Cell(2, 1).Value = "Porsche";
        ws.Cell(2, 2).Value = "911";
        ws.Cell(2, 3).FormulaA1 = "CONCATENATE(A2, \" \", B2)";
        ws.Cell(2, 4).Value = "2024.0";
        ws.Cell(2, 5).Value = "16,50,000";
        ws.Cell(2, 6).Value = "N/A";
        ws.Cell(2, 7).Value = "View Photo";
        ws.Cell(2, 7).SetHyperlink(new XLHyperlink("https://dealer.example.com/photos/porsche-911.jpg"));
        ws.Cell(2, 8).Value = "https://cdn.example.com/v2.0/1,000.jpg";

        // Row 3: Ghost row (all whitespace and sentinel values -> must be skipped)
        ws.Cell(3, 1).Value = "NULL";
        ws.Cell(3, 2).Value = "none";
        ws.Cell(3, 3).Value = "-";
        ws.Cell(3, 4).Value = "--";
        ws.Cell(3, 5).Value = "na";
        ws.Cell(3, 6).Value = "   \u00A0  ";

        // Row 4: Another valid row with integer float and Indian commas + decimal .00
        ws.Cell(4, 1).Value = "BMW";
        ws.Cell(4, 2).Value = "M3";
        ws.Cell(4, 3).Value = "BMW M3";
        ws.Cell(4, 4).Value = "2025.00";
        ws.Cell(4, 5).Value = "1,25,000.0";
        ws.Cell(4, 6).Value = "NULL";
        ws.Cell(4, 7).Value = "http://cdn.example.com/bmw.png";
        ws.Cell(4, 8).Value = "http://cdn.example.com/2025.0/img.webp";

        using MemoryStream ms = SaveWorkbookToStream(wb);
        WorkbookCleanerService service = CreateService();

        CleanedWorkbookDto result = service.CleanWorkbook(ms, "cleaning.xlsx");

        Assert.Equal(2, result.TotalDataRows);

        Dictionary<string, string> row1 = result.AllCleanedRows[0];
        Assert.Equal("Porsche 911", row1["FullTitle"]);
        Assert.Equal("2024", row1["Year"]);
        Assert.Equal("1650000", row1["Price"]);
        Assert.Equal(string.Empty, row1["Notes"]);
        Assert.Equal("https://dealer.example.com/photos/porsche-911.jpg", row1["PhotoLink"]);
        Assert.Equal("https://cdn.example.com/v2.0/1,000.jpg", row1["RawUrlWithNumbers"]);

        Dictionary<string, string> row2 = result.AllCleanedRows[1];
        Assert.Equal("2025", row2["Year"]);
        Assert.Equal("125000", row2["Price"]);
        Assert.Equal(string.Empty, row2["Notes"]);
        Assert.Equal("http://cdn.example.com/2025.0/img.webp", row2["RawUrlWithNumbers"]);
    }

    [Fact]
    public void CleanWorkbook_ExceedingMaxDataRowsPerWorkbook_ThrowsValidationException()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Vehicles");
        ws.Cell(1, 1).Value = "Make";
        for (int i = 0; i < 4; i++)
        {
            ws.Cell(i + 2, 1).Value = $"Make-{i}";
        }

        using MemoryStream ms = SaveWorkbookToStream(wb);
        WorkbookCleanerService service = CreateService(new WorkbookCleaningOptions
        {
            MaxDataRowsPerWorkbook = 3
        });

        var ex = Assert.Throws<ValidationException>(() => service.CleanWorkbook(ms, "too-many-rows.xlsx"));
        Assert.Contains("maximum limit of 3", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SelectDiverseSamples_PrioritizesDistinctVehiclesOverDuplicateFirstTenRows()
    {
        var headers = new List<string> { "Make", "Model", "Year", "PhotoUrl" };
        var rows = new List<Dictionary<string, string>>();

        // 10 rows of exact same vehicle with different photo URLs
        for (int i = 1; i <= 10; i++)
        {
            rows.Add(new Dictionary<string, string>
            {
                ["Make"] = "Porsche",
                ["Model"] = "911 GT3",
                ["Year"] = "2025",
                ["PhotoUrl"] = $"https://example.com/porsche-{i}.jpg"
            });
        }

        // Followed by 3 distinct vehicles
        rows.Add(new Dictionary<string, string>
        {
            ["Make"] = "BMW",
            ["Model"] = "M4 Competition",
            ["Year"] = "2025",
            ["PhotoUrl"] = "https://example.com/bmw.jpg"
        });
        rows.Add(new Dictionary<string, string>
        {
            ["Make"] = "Audi",
            ["Model"] = "RS6 Avant",
            ["Year"] = "2024",
            ["PhotoUrl"] = "https://example.com/audi.jpg"
        });
        rows.Add(new Dictionary<string, string>
        {
            ["Make"] = "Mercedes-Benz",
            ["Model"] = "AMG GT",
            ["Year"] = "2026",
            ["PhotoUrl"] = "https://example.com/amg.jpg"
        });

        List<Dictionary<string, string>> samples = WorkbookCleanerService.SelectDiverseSamples(rows, headers, sampleCount: 10);

        Assert.Equal(10, samples.Count);
        Assert.Contains(samples, r => r["Make"] == "Porsche");
        Assert.Contains(samples, r => r["Make"] == "BMW");
        Assert.Contains(samples, r => r["Make"] == "Audi");
        Assert.Contains(samples, r => r["Make"] == "Mercedes-Benz");
    }
}
