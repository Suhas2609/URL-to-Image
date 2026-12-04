using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Images;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Models;
using VehicleImage.Api.Services;

namespace VehicleImage.IntegrationTests;

public class Phase1WorkbookCleaningTests : IAsyncLifetime
{
    private MockSupplierServer _supplier = null!;
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _supplier = await MockSupplierServer.StartAsync();
        _factory = new ApiFactory(_supplier.Port, services =>
        {
            services.PostConfigure<GoogleDriveOptions>(options =>
            {
                options.ApiKey = "test-drive-api-key";
                options.ApiBaseUrl = _supplier.Url("/drive/v3");
            });
            services.PostConfigure<IngressOptions>(options =>
            {
                options.GoogleSheetsBaseUrl = _supplier.Url("");
            });
        });
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        await _supplier.DisposeAsync();
    }

    [Fact]
    public async Task CleanEndpoint_MessyMultiSheetWorkbook_CleansCellsAndExtractsDiverseSamples()
    {
        byte[] xlsxBytes = BuildMessyInventoryWorkbookBytes();

        using var form = new MultipartFormDataContent();
        var xlsxContent = new ByteArrayContent(xlsxBytes);
        xlsxContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(xlsxContent, "files", "dealer-inventory.xlsx");

        var imageContent = new ByteArrayContent(_supplier.ValidJpegBytes);
        imageContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
        form.Add(imageContent, "files", "hero.jpg");

        form.Add(new StringContent(_supplier.Url("/fixtures/images/valid-car.webp")), "sourceUrls");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/clean", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var preview = await response.Content.ReadFromJsonAsync<WorkbookCleanPreviewResponse>();
        Assert.NotNull(preview);
        Assert.NotEqual(Guid.Empty, preview.BatchId);
        Assert.Equal(1, preview.WorkbookCount);
        Assert.Equal(1, preview.ImageCount);
        Assert.Equal(1, preview.ExternalImageUrlCount);

        CleanedWorkbookPreviewItem wb = Assert.Single(preview.Workbooks);
        Assert.Equal("dealer-inventory.xlsx", wb.SourceName);
        Assert.Equal("Inventory", wb.WorksheetName);
        Assert.Equal(["Make", "Model", "Year", "Price", "Image", "Image_2", "Column_G"], wb.Headers);
        Assert.Equal(12, wb.TotalDataRows); // 13 populated rows minus 1 ghost row
        Assert.Equal(10, wb.SampleRows.Count);

        // Diverse sample selection must include BMW and Audi alongside Porsche even though rows 1..10 are Porsche
        Assert.Contains(wb.SampleRows, r => r["Make"] == "BMW");
        Assert.Contains(wb.SampleRows, r => r["Make"] == "Audi");

        // Verify cell cleaning on Row 1 sample (Porsche 911)
        Dictionary<string, string> firstSample = wb.SampleRows[0];
        Assert.Equal("Porsche", firstSample["Make"]);
        Assert.Equal("2024", firstSample["Year"]);
        Assert.Equal("1650000", firstSample["Price"]);
        Assert.Equal("https://supplier.test/fixtures/images/porsche-hyperlink.jpg", firstSample["Image"]);
        Assert.Equal(string.Empty, firstSample["Image_2"]); // normalized from "N/A"
        Assert.Equal("https://supplier.test/v2.0/1,000.png", firstSample["Column_G"]);
    }

    [Fact]
    public async Task WorkbookCleanerService_PreservesAllCleanedRowsAndPhase0Assets()
    {
        byte[] xlsxBytes = BuildMessyInventoryWorkbookBytes();

        using var ms = new MemoryStream(xlsxBytes);
        IFormFile xlsxFormFile = new FormFile(ms, 0, ms.Length, "files", "inventory.xlsx")
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
        };

        using IServiceScope scope = _factory.Services.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IIngressSourceResolver>();
        var cleaner = scope.ServiceProvider.GetRequiredService<IWorkbookCleanerService>();

        await using IngressBatchResult ingressBatch = await resolver.ResolveAsync(
            [xlsxFormFile],
            [_supplier.Url("/fixtures/images/valid-car.jpg")]);

        await using CleanedWorkbookBatchResult cleanedBatch = await cleaner.CleanWorkbooksAsync(ingressBatch);

        Assert.Equal(ingressBatch.BatchId, cleanedBatch.BatchId);
        Assert.Single(cleanedBatch.ExternalImageUrls);

        CleanedWorkbookDto cleanedWorkbook = Assert.Single(cleanedBatch.Workbooks);
        Assert.Equal(12, cleanedWorkbook.TotalDataRows);
        Assert.Equal(12, cleanedWorkbook.AllCleanedRows.Count);
        Assert.Equal(10, cleanedWorkbook.SampleRows.Count);
    }

    [Fact]
    public async Task CleanEndpoint_FakeXlsxArchive_Returns400BadRequest()
    {
        using var form = new MultipartFormDataContent();
        var fakeXlsx = new ByteArrayContent("not a real xlsx archive"u8.ToArray());
        fakeXlsx.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(fakeXlsx, "files", "spoofed.xlsx");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/clean", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var failure = await response.Content.ReadFromJsonAsync<ImageFailureResponse>();
        Assert.NotNull(failure);
        Assert.Equal(ErrorCodes.ValidationFailed, failure.Code);
    }

    [Fact]
    public async Task CleanEndpoint_HeaderOnlyWorkbook_Returns400WithClearMessage()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("Empty");
        ws.Cell(1, 1).Value = "Make";
        ws.Cell(1, 2).Value = "Model";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);

        using var form = new MultipartFormDataContent();
        var xlsxContent = new ByteArrayContent(ms.ToArray());
        xlsxContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(xlsxContent, "files", "headers-only.xlsx");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/clean", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var failure = await response.Content.ReadFromJsonAsync<ImageFailureResponse>();
        Assert.NotNull(failure);
        Assert.Contains("Spreadsheet contains no vehicle data rows.", failure.Detail);
    }

    private static byte[] BuildMessyInventoryWorkbookBytes()
    {
        using var wb = new XLWorkbook();

        // Hidden tab that must be skipped
        IXLWorksheet hiddenSheet = wb.Worksheets.Add("Config");
        hiddenSheet.Cell(1, 1).Value = "Internal";
        hiddenSheet.Cell(2, 1).Value = "Ignore";
        hiddenSheet.Visibility = XLWorksheetVisibility.Hidden;

        // Visible target sheet
        IXLWorksheet sheet = wb.Worksheets.Add("Inventory");
        sheet.Cell(1, 1).Value = " \u200BMake\u00A0\n ";
        sheet.Cell(1, 2).Value = "Model";
        sheet.Cell(1, 3).Value = "Year";
        sheet.Cell(1, 4).Value = "Price";
        sheet.Cell(1, 5).Value = "Image";
        sheet.Cell(1, 6).Value = "image";
        // Col 7 (G) deliberately left blank in Row 1 to test Column_G assignment

        // 10 rows for Porsche 911 (Row 2..11)
        for (int i = 0; i < 10; i++)
        {
            int r = i + 2;
            sheet.Cell(r, 1).Value = "Porsche";
            sheet.Cell(r, 2).Value = "911";
            sheet.Cell(r, 3).Value = "2024.0";
            sheet.Cell(r, 4).Value = "16,50,000";
            sheet.Cell(r, 5).Value = i == 0 ? "View Photo" : $"https://supplier.test/porsche-{i + 1}.jpg";
            if (i == 0)
            {
                sheet.Cell(r, 5).SetHyperlink(new XLHyperlink("https://supplier.test/fixtures/images/porsche-hyperlink.jpg"));
            }
            sheet.Cell(r, 6).Value = i == 0 ? "N/A" : "NULL";
            sheet.Cell(r, 7).Value = i == 0
                ? "https://supplier.test/v2.0/1,000.png"
                : $"https://supplier.test/extra-{i}.png";
        }

        // Row 12: Ghost row (must be skipped)
        sheet.Cell(12, 1).Value = "-";
        sheet.Cell(12, 2).Value = "none";
        sheet.Cell(12, 3).Value = "   ";

        // Row 13: BMW M3
        sheet.Cell(13, 1).Value = "BMW";
        sheet.Cell(13, 2).Value = "M3";
        sheet.Cell(13, 3).Value = "2025.0";
        sheet.Cell(13, 4).Value = "95,00,000";
        sheet.Cell(13, 5).Value = "https://supplier.test/bmw-m3.jpg";
        sheet.Cell(13, 6).Value = "none";
        sheet.Cell(13, 7).Value = "Competition";

        // Row 14: Audi RS6
        sheet.Cell(14, 1).Value = "Audi";
        sheet.Cell(14, 2).Value = "RS6";
        sheet.Cell(14, 3).Value = "2026.0";
        sheet.Cell(14, 4).Value = "1,40,00,000";
        sheet.Cell(14, 5).Value = "https://supplier.test/audi-rs6.jpg";
        sheet.Cell(14, 6).Value = "-";
        sheet.Cell(14, 7).Value = "Avant";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
