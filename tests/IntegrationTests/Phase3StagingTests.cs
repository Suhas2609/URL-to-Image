using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;
using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;

namespace VehicleImage.IntegrationTests;

public class Phase3StagingTests : IAsyncLifetime
{
    private MockSupplierServer _supplier = null!;
    private ConcurrentDictionary<string, PutObjectRequestSnapshot> _s3Store = null!;
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _supplier = await MockSupplierServer.StartAsync();
        _s3Store = new ConcurrentDictionary<string, PutObjectRequestSnapshot>(StringComparer.Ordinal);

        _factory = new ApiFactory(_supplier.Port, services =>
        {
            services.PostConfigure<AiWorkerOptions>(options =>
            {
                options.BaseUrl = $"http://127.0.0.1:{_supplier.Port}";
                options.TimeoutSeconds = 10;
            });

            services.PostConfigure<AwsS3Options>(options =>
            {
                options.BucketName = "integration-staging-bucket";
                options.Region = "ap-south-1";
                options.MaxImageDownloadConcurrency = 4;
            });

            services.RemoveAll<IAmazonS3>();
            services.AddSingleton<IAmazonS3>(TestS3Proxy.Create(_s3Store));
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
    public async Task StageEndpoint_EndToEnd_StagesValidImages_RecordsFailures_EnrichesDescriptions_AndFlagsMissingMedia()
    {
        byte[] xlsxBytes = BuildPhase3WorkbookBytes(
            validRemoteUrl: _supplier.Url("/fixtures/images/large-car.jpg"),
            brokenRemoteUrl: _supplier.Url("/fixtures/images/does-not-exist.jpg"));

        using var form = new MultipartFormDataContent();

        var xlsxContent = new ByteArrayContent(xlsxBytes);
        xlsxContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(xlsxContent, "files", "staging-inventory.xlsx");

        var localImg = new ByteArrayContent(_supplier.ValidWebPBytes);
        localImg.Headers.ContentType = MediaTypeHeaderValue.Parse("image/webp");
        form.Add(localImg, "files", "local-front.webp");

        HttpResponseMessage response = await _client.PostAsync("/api/vehicles/import/stage", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var staged = await response.Content.ReadFromJsonAsync<StagedBatchResponse>();
        Assert.NotNull(staged);
        Assert.NotEqual(Guid.Empty, staged.BatchId);
        Assert.Equal(2, staged.TotalVehicles);
        Assert.Equal(1, staged.ReadyCount);
        Assert.Equal(1, staged.NeedsAttentionCount);
        Assert.Equal(2, staged.TotalStagedImages);
        Assert.Equal(2, staged.TotalFailedImages);

        // Vehicle 1: Porsche with 1 valid external image + 1 local image + 1 broken URL => Ready
        StagedVehicleItem porsche = staged.Vehicles[0];
        Assert.Equal("Porsche", porsche.Make);
        Assert.Equal("Ready", porsche.ValidationStatus);
        Assert.Empty(porsche.MissingFields);
        Assert.True(porsche.DescriptionGenerated);
        Assert.Contains("Porsche", porsche.Description);
        Assert.Equal(2, porsche.StagedImages.Count);
        Assert.Equal(1, porsche.StagedImages[0].DisplayOrder);
        Assert.True(porsche.StagedImages[0].IsPrimary);
        Assert.Equal(2, porsche.StagedImages[1].DisplayOrder);
        Assert.False(porsche.StagedImages[1].IsPrimary);
        Assert.Single(porsche.FailedImages);
        Assert.Equal("Failed", porsche.FailedImages[0].Status);

        // Vehicle 2: Toyota with only a 404 image => 0 staged images => NeedsAttention with "Images"
        StagedVehicleItem toyota = staged.Vehicles[1];
        Assert.Equal("Toyota", toyota.Make);
        Assert.Equal("NeedsAttention", toyota.ValidationStatus);
        Assert.Contains("Images", toyota.MissingFields);
        Assert.Empty(toyota.StagedImages);
        Assert.Single(toyota.FailedImages);
        Assert.True(toyota.DescriptionGenerated);

        // Verify S3 objects stored under staging/{batchId}/ with AES256 encryption
        Assert.Equal(2, _s3Store.Count);
        Assert.All(_s3Store.Values, obj =>
        {
            Assert.StartsWith($"staging/{staged.BatchId}/cand-0001/", obj.Key);
            Assert.Equal(ServerSideEncryptionMethod.AES256, obj.EncryptionMethod);
            Assert.True(obj.SizeBytes > 0);
        });
    }

    [Fact]
    public async Task RegenerateDescriptionEndpoint_ReturnsUpdatedProse()
    {
        var req = new RegenerateDescriptionRequest(
            CandidateId: "cand-0042",
            Make: "Audi",
            Model: "RS6",
            Variant: "Avant",
            Year: 2025,
            VinOrStockNumber: "AUDI-RS6-42",
            KmRan: 3200,
            FuelType: "Petrol",
            Transmission: "Automatic",
            AskingPrice: 18500000m,
            ExistingDescription: "Short note",
            Metadata: new Dictionary<string, string> { ["Color"] = "Nardo Grey" });

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles/import/regenerate-description", req);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<RegenerateDescriptionResponse>();
        Assert.NotNull(body);
        Assert.Equal("cand-0042", body.CandidateId);
        Assert.True(body.WasGenerated);
        Assert.Null(body.Error);
        Assert.Contains("Audi", body.Description);
    }

    [Fact]
    public async Task DeleteStagingBatchEndpoint_RemovesObjectsAndReturns204NoContent()
    {
        byte[] xlsxBytes = BuildSingleValidVehicleWorkbook(_supplier.Url("/fixtures/images/large-car.jpg"));

        using var form = new MultipartFormDataContent();
        var xlsxContent = new ByteArrayContent(xlsxBytes);
        xlsxContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(xlsxContent, "files", "cleanup-check.xlsx");

        HttpResponseMessage stageResponse = await _client.PostAsync("/api/vehicles/import/stage", form);
        Assert.Equal(HttpStatusCode.OK, stageResponse.StatusCode);
        var staged = await stageResponse.Content.ReadFromJsonAsync<StagedBatchResponse>();
        Assert.NotNull(staged);
        Assert.Single(_s3Store);

        HttpResponseMessage deleteResponse = await _client.DeleteAsync($"/api/vehicles/import/staging/{staged.BatchId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
        Assert.Empty(_s3Store);
    }

    private static byte[] BuildPhase3WorkbookBytes(string validRemoteUrl, string brokenRemoteUrl)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet sheet = wb.Worksheets.Add("Inventory");
        sheet.Cell(1, 1).Value = "Make";
        sheet.Cell(1, 2).Value = "Model";
        sheet.Cell(1, 3).Value = "Variant";
        sheet.Cell(1, 4).Value = "Year";
        sheet.Cell(1, 5).Value = "VIN";
        sheet.Cell(1, 6).Value = "Image";
        sheet.Cell(1, 7).Value = "Extra Photo";
        sheet.Cell(1, 8).Value = "Broken Photo";

        sheet.Cell(2, 1).Value = "Porsche";
        sheet.Cell(2, 2).Value = "911";
        sheet.Cell(2, 3).Value = "Carrera";
        sheet.Cell(2, 4).Value = "2024";
        sheet.Cell(2, 5).Value = "STK-911";
        sheet.Cell(2, 6).Value = validRemoteUrl;
        sheet.Cell(2, 7).Value = "local-front.webp";
        sheet.Cell(2, 8).Value = brokenRemoteUrl;

        sheet.Cell(3, 1).Value = "Toyota";
        sheet.Cell(3, 2).Value = "Camry";
        sheet.Cell(3, 3).Value = "LE";
        sheet.Cell(3, 4).Value = "2023";
        sheet.Cell(3, 5).Value = "STK-CAMRY";
        sheet.Cell(3, 6).Value = brokenRemoteUrl;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static byte[] BuildSingleValidVehicleWorkbook(string validRemoteUrl)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet sheet = wb.Worksheets.Add("Inventory");
        sheet.Cell(1, 1).Value = "Make";
        sheet.Cell(1, 2).Value = "Model";
        sheet.Cell(1, 3).Value = "Variant";
        sheet.Cell(1, 4).Value = "Year";
        sheet.Cell(1, 5).Value = "Image";

        sheet.Cell(2, 1).Value = "BMW";
        sheet.Cell(2, 2).Value = "M3";
        sheet.Cell(2, 3).Value = "Competition";
        sheet.Cell(2, 4).Value = "2025";
        sheet.Cell(2, 5).Value = validRemoteUrl;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private sealed record PutObjectRequestSnapshot(
        string Key,
        string ContentType,
        ServerSideEncryptionMethod? EncryptionMethod,
        long SizeBytes);

    private class TestS3Proxy : DispatchProxy
    {
        private ConcurrentDictionary<string, PutObjectRequestSnapshot> _store = null!;

        public static IAmazonS3 Create(ConcurrentDictionary<string, PutObjectRequestSnapshot> store)
        {
            object proxy = Create<IAmazonS3, TestS3Proxy>();
            ((TestS3Proxy)proxy)._store = store;
            return (IAmazonS3)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IAmazonS3.PutObjectAsync) => HandlePut((PutObjectRequest)args![0]!),
                nameof(IAmazonS3.GetPreSignedURLAsync) => HandlePresign((GetPreSignedUrlRequest)args![0]!),
                nameof(IAmazonS3.ListObjectsV2Async) => HandleList((ListObjectsV2Request)args![0]!),
                nameof(IAmazonS3.DeleteObjectsAsync) => HandleDelete((DeleteObjectsRequest)args![0]!),
                _ => throw new NotImplementedException($"Method {targetMethod?.Name} not implemented in TestS3Proxy.")
            };
        }

        private Task<PutObjectResponse> HandlePut(PutObjectRequest req)
        {
            using var ms = new MemoryStream();
            req.InputStream.CopyTo(ms);
            _store[req.Key] = new PutObjectRequestSnapshot(
                req.Key,
                req.ContentType,
                req.ServerSideEncryptionMethod,
                ms.Length);
            return Task.FromResult(new PutObjectResponse());
        }

        private Task<string> HandlePresign(GetPreSignedUrlRequest req)
            => Task.FromResult($"https://{req.BucketName}.s3.ap-south-1.amazonaws.com/{req.Key}?X-Amz-Signature=mock");

        private Task<ListObjectsV2Response> HandleList(ListObjectsV2Request req)
        {
            List<S3Object> objs = _store.Keys
                .Where(k => k.StartsWith(req.Prefix ?? string.Empty, StringComparison.Ordinal))
                .Select(k => new S3Object { Key = k })
                .ToList();

            return Task.FromResult(new ListObjectsV2Response
            {
                S3Objects = objs,
                IsTruncated = false
            });
        }

        private Task<DeleteObjectsResponse> HandleDelete(DeleteObjectsRequest req)
        {
            foreach (KeyVersion kv in req.Objects ?? [])
            {
                _store.TryRemove(kv.Key, out _);
            }
            return Task.FromResult(new DeleteObjectsResponse());
        }
    }
}
