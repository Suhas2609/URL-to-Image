using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;

namespace VehicleImage.IntegrationTests;

public class Phase2MappingAndGroupingTests : IAsyncLifetime
{
    private MockSupplierServer _supplier = null!;
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _supplier = await MockSupplierServer.StartAsync();
        _factory = new ApiFactory(_supplier.Port, services =>
        {
            services.PostConfigure<AiWorkerOptions>(options =>
            {
                options.BaseUrl = $"http://127.0.0.1:{_supplier.Port}";
                options.TimeoutSeconds = 10;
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
    public async Task MapPreviewEndpoint_EndToEnd_GroupsMultiRowVehicles_ParsesFields_PacksMetadata_AndQuarantinesMissingFields()
    {
        byte[] xlsxBytes = BuildDealerWorkbookBytes();

        using var form = new MultipartFormDataContent();
        var xlsxContent = new ByteArrayContent(xlsxBytes);
        xlsxContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(xlsxContent, "files", "dealer-stock.xlsx");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/map-preview", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var preview = await response.Content.ReadFromJsonAsync<MapPreviewResponse>();
        Assert.NotNull(preview);
        Assert.NotEqual(Guid.Empty, preview.BatchId);
        Assert.Equal(2, preview.TotalVehicles);
        Assert.Equal(1, preview.ReadyCount);
        Assert.Equal(1, preview.NeedsAttentionCount);
        Assert.NotNull(preview.ColumnMapping);
        Assert.Equal("Brand", preview.ColumnMapping.Make);
        Assert.Equal("Stock ID", preview.ColumnMapping.VinOrStockNumber);
        Assert.Equal(["Front Photo", "Gallery URLs"], preview.ColumnMapping.ImageUrlColumns);
        Assert.Equal(["Color", "RC Status", "Insurance"], preview.ColumnMapping.UnmappedHeaders);

        // Vehicle 1: Porsche 911 collapsed across 2 rows + multi-URL cell -> Ready with 4 unique images
        MappedVehicleCandidate porsche = preview.Vehicles[0];
        Assert.Equal("Ready", porsche.ValidationStatus);
        Assert.Empty(porsche.MissingFields);
        Assert.Equal("Porsche", porsche.Make);
        Assert.Equal("911", porsche.Model);
        Assert.Equal("Carrera S", porsche.Variant);
        Assert.Equal(2024, porsche.Year);
        Assert.Equal("STK-911", porsche.VinOrStockNumber);
        Assert.Equal(12500, porsche.KmRan);
        Assert.Equal(16500000m, porsche.AskingPrice);
        Assert.Equal(
            [
                "https://cdn.example.com/p1.jpg",
                "https://cdn.example.com/p2.jpg",
                "https://cdn.example.com/p3.jpg",
                "https://cdn.example.com/p4.jpg"
            ],
            porsche.ImageUrls);
        Assert.Equal("Guards Red", porsche.Metadata["Color"]);
        Assert.Equal("Active", porsche.Metadata["RC Status"]);
        Assert.Equal("Zero Dep", porsche.Metadata["Insurance"]);

        var metaParsed = JsonSerializer.Deserialize<Dictionary<string, string>>(porsche.MetadataJson);
        Assert.NotNull(metaParsed);
        Assert.Equal("Guards Red", metaParsed["Color"]);

        // Vehicle 2: BMW X5 missing Variant & Year -> quarantined as NeedsAttention
        MappedVehicleCandidate bmw = preview.Vehicles[1];
        Assert.Equal("NeedsAttention", bmw.ValidationStatus);
        Assert.Equal(["Variant", "Year"], bmw.MissingFields);
        Assert.Equal("BMW", bmw.Make);
        Assert.Equal("X5", bmw.Model);
        Assert.Single(bmw.ImageUrls);
    }

    private static byte[] BuildDealerWorkbookBytes()
    {
        using var wb = new XLWorkbook();
        IXLWorksheet sheet = wb.Worksheets.Add("Stock");

        sheet.Cell(1, 1).Value = "Brand";
        sheet.Cell(1, 2).Value = "Car Name";
        sheet.Cell(1, 3).Value = "Trim";
        sheet.Cell(1, 4).Value = "Model Year";
        sheet.Cell(1, 5).Value = "Stock ID";
        sheet.Cell(1, 6).Value = "Odometer";
        sheet.Cell(1, 7).Value = "Fuel";
        sheet.Cell(1, 8).Value = "Gearbox";
        sheet.Cell(1, 9).Value = "Asking Price";
        sheet.Cell(1, 10).Value = "Notes";
        sheet.Cell(1, 11).Value = "Front Photo";
        sheet.Cell(1, 12).Value = "Gallery URLs";
        sheet.Cell(1, 13).Value = "Color";
        sheet.Cell(1, 14).Value = "RC Status";
        sheet.Cell(1, 15).Value = "Insurance";

        // Row 2: Porsche 911 primary row
        sheet.Cell(2, 1).Value = "Porsche";
        sheet.Cell(2, 2).Value = "911";
        sheet.Cell(2, 3).Value = "Carrera S";
        sheet.Cell(2, 4).Value = "2024.0";
        sheet.Cell(2, 5).Value = "STK-911";
        sheet.Cell(2, 6).Value = "12,500 kms";
        sheet.Cell(2, 7).Value = "Petrol";
        sheet.Cell(2, 8).Value = "PDK Automatic";
        sheet.Cell(2, 9).Value = "₹1,65,00,000";
        sheet.Cell(2, 10).Value = "Clean history";
        sheet.Cell(2, 11).Value = "https://cdn.example.com/p1.jpg";
        sheet.Cell(2, 12).Value = "https://cdn.example.com/p2.jpg, https://cdn.example.com/p3.jpg";
        sheet.Cell(2, 13).Value = "Guards Red";
        sheet.Cell(2, 14).Value = "Active";
        sheet.Cell(2, 15).Value = "Zero Dep";

        // Row 3: Sparse fill-down photo row for Porsche 911
        sheet.Cell(3, 11).Value = "https://cdn.example.com/p4.jpg";

        // Row 4: BMW X5 missing Variant and Year -> NeedsAttention
        sheet.Cell(4, 1).Value = "BMW";
        sheet.Cell(4, 2).Value = "X5";
        sheet.Cell(4, 3).Value = "N/A";
        sheet.Cell(4, 4).Value = "-";
        sheet.Cell(4, 5).Value = "STK-X5";
        sheet.Cell(4, 6).Value = "30000 km";
        sheet.Cell(4, 7).Value = "Diesel";
        sheet.Cell(4, 8).Value = "Automatic";
        sheet.Cell(4, 9).Value = "INR 7500000";
        sheet.Cell(4, 11).Value = "https://cdn.example.com/x5.jpg";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
