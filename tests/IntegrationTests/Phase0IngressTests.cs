using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Images;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Services;

namespace VehicleImage.IntegrationTests;

public class Phase0IngressTests : IAsyncLifetime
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

    [Theory]
    [InlineData("vehicles.csv", "text/csv")]
    [InlineData("legacy.xls", "application/vnd.ms-excel")]
    public async Task Ingress_CsvOrXlsFile_Returns400BadRequest(string fileName, string contentType)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent("Make,Model,Year\nPorsche,911,2026"u8.ToArray());
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "files", fileName);

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/ingress", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var failure = await response.Content.ReadFromJsonAsync<ImageFailureResponse>();
        Assert.NotNull(failure);
        Assert.Equal(ErrorCodes.ValidationFailed, failure.Code);
    }

    [Fact]
    public async Task Ingress_LocalXlsxAndImages_SucceedsAndClassifiesStreams()
    {
        using var form = new MultipartFormDataContent();

        var xlsxContent = new ByteArrayContent(_supplier.ValidMinimalXlsxBytes);
        xlsxContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(xlsxContent, "files", "catalog.xlsx");

        var jpgContent = new ByteArrayContent(_supplier.ValidJpegBytes);
        jpgContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
        form.Add(jpgContent, "files", "porsche.jpg");

        var pngContent = new ByteArrayContent(_supplier.ValidPngBytes);
        pngContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(pngContent, "files", "bmw.png");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/ingress", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var batch = await response.Content.ReadFromJsonAsync<IngressBatchResponse>();
        Assert.NotNull(batch);
        Assert.NotEqual(Guid.Empty, batch.BatchId);
        Assert.Equal(1, batch.WorkbookCount);
        Assert.Equal(2, batch.ImageCount);
        Assert.Equal(0, batch.ExternalImageUrlCount);
        Assert.Equal("catalog.xlsx", batch.Workbooks[0].FileName);
        Assert.Equal("LocalFile", batch.Workbooks[0].SourceKind);
    }

    [Fact]
    public async Task Ingress_PublicGoogleSheetsUrl_ExportsValidXlsxStream()
    {
        using var form = new MultipartFormDataContent();
        form.Add(
            new StringContent("https://docs.google.com/spreadsheets/d/public-sheet-valid-12345/edit#gid=0"),
            "sourceUrls");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/ingress", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var batch = await response.Content.ReadFromJsonAsync<IngressBatchResponse>();
        Assert.NotNull(batch);
        Assert.Equal(1, batch.WorkbookCount);
        Assert.Equal("google-sheet-public-sheet-valid-12345.xlsx", batch.Workbooks[0].FileName);
        Assert.Equal("GoogleSheets", batch.Workbooks[0].SourceKind);
    }

    [Fact]
    public async Task Ingress_GoogleDriveFolderWithMixedFiles_EnumeratesXlsxSheetsAndImagesWithWarnings()
    {
        using var form = new MultipartFormDataContent();
        form.Add(
            new StringContent("https://drive.google.com/drive/folders/drive-folder-mixed-ingress-12345"),
            "sourceUrls");
        form.Add(
            new StringContent(_supplier.Url("/fixtures/images/valid-car.webp")),
            "sourceUrls");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/ingress", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var batch = await response.Content.ReadFromJsonAsync<IngressBatchResponse>();
        Assert.NotNull(batch);
        Assert.Equal(2, batch.WorkbookCount); // vehicles.xlsx + inventory-sheet exported as .xlsx
        Assert.Equal(1, batch.ImageCount);    // hero.jpg
        Assert.Equal(1, batch.ExternalImageUrlCount); // valid-car.webp
        Assert.Equal(2, batch.SourceWarnings.Count);  // legacy.csv + subfolder skipped
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.5.4", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("::1", true)]
    [InlineData("8.8.8.8", false)]
    public void IsNonPublicIpAddress_ClassifiesPrivateAndPublicIpsCorrectly(string ipText, bool expectedBlocked)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedBlocked, IngressSourceResolver.IsNonPublicIpAddress(ip));
    }
}
