using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Data;
using VehicleImage.Api.DTOs.Vehicles;

namespace VehicleImage.IntegrationTests;

public class Phase5CommitAndExportTests : IAsyncLifetime
{
    private MockSupplierServer _supplier = null!;
    private ConcurrentDictionary<string, StoredS3Entry> _s3Store = null!;
    private bool _simulateDbFailure;
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _supplier = await MockSupplierServer.StartAsync();
        _s3Store = new ConcurrentDictionary<string, StoredS3Entry>(StringComparer.Ordinal);
        _simulateDbFailure = false;

        _factory = new ApiFactory(_supplier.Port, services =>
        {
            services.PostConfigure<AwsS3Options>(options =>
            {
                options.BucketName = "phase5-test-bucket";
                options.Region = "ap-south-1";
                options.StagingPrefix = "staging";
                options.VehiclesPrefix = "vehicles";
            });

            services.RemoveAll<IAmazonS3>();
            services.AddSingleton<IAmazonS3>(Phase5S3Proxy.Create(_s3Store));

            // Replace SqliteApplicationDbContext options with an interceptor toggle to test rollback cleanly
            var descriptors = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<SqliteApplicationDbContext>)).ToList();
            foreach (var d in descriptors)
            {
                services.Remove(d);
            }

            services.AddDbContext<SqliteApplicationDbContext>((sp, options) =>
            {
                options.UseSqlite($"Data Source={_factory.TempSqliteDbPath}");
                options.AddInterceptors(new FailingSaveChangesInterceptor(() => _simulateDbFailure));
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
    public async Task CommitEndpoint_PromotesS3Images_PersistsVehiclesAndOrderedImages_AndPurgesStaging()
    {
        Guid batchId = Guid.NewGuid();
        string key1 = $"staging/{batchId}/cand-0001/01_front.jpg";
        string key2 = $"staging/{batchId}/cand-0001/02_rear.png";
        _s3Store[key1] = new StoredS3Entry(key1, "image/jpeg", ServerSideEncryptionMethod.AES256, 2048);
        _s3Store[key2] = new StoredS3Entry(key2, "image/png", ServerSideEncryptionMethod.AES256, 4096);

        var request = new CommitStagedBatchRequest(
            BatchId: batchId,
            Vehicles:
            [
                new CommitStagedVehicleItem
                {
                    CandidateId = "cand-0001",
                    Make = "Porsche",
                    Model = "911",
                    Variant = "Carrera S",
                    Year = 2024,
                    VinOrStockNumber = "STK-911-PHASE5",
                    KmRan = 4200,
                    FuelType = "Petrol",
                    Transmission = "PDK Automatic",
                    AskingPrice = 16500000m,
                    Description = "Guards Red Porsche 911 Carrera S with full dealer service records.",
                    Metadata = new Dictionary<string, string>
                    {
                        ["Color"] = "Guards Red",
                        ["RC Status"] = "Active",
                        ["Insurance"] = "Comprehensive"
                    },
                    Images =
                    [
                        new CommitStagedImageItem { StagingKey = key2, DisplayOrder = 2, IsPrimary = false, ContentType = "image/png", SizeBytes = 4096, Width = 800, Height = 600 },
                        new CommitStagedImageItem { StagingKey = key1, DisplayOrder = 1, IsPrimary = true, ContentType = "image/jpeg", SizeBytes = 2048, Width = 1280, Height = 800 }
                    ]
                }
            ]);

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles/import/commit", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var commitResult = await response.Content.ReadFromJsonAsync<CommitStagedBatchResponse>();
        Assert.NotNull(commitResult);
        Assert.Equal(batchId, commitResult.BatchId);
        Assert.Equal(1, commitResult.CommittedCount);
        Assert.Equal(0, commitResult.SkippedCount);
        Guid createdId = Assert.Single(commitResult.CreatedVehicleIds);

        // Verify persisted entity via GET /api/vehicles/{id}
        VehicleResponse? fetched = await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{createdId}");
        Assert.NotNull(fetched);
        Assert.Equal("Porsche", fetched.Make);
        Assert.Equal("Carrera S", fetched.Variant);
        Assert.Equal("STK-911-PHASE5", fetched.VinOrStockNumber);
        Assert.Equal(4200, fetched.KmRan);
        Assert.Equal("Petrol", fetched.FuelType);
        Assert.Equal("PDK Automatic", fetched.Transmission);
        Assert.Equal(16500000m, fetched.AskingPrice);
        Assert.Contains("Guards Red", fetched.Description);
        Assert.NotNull(fetched.MetadataJson);
        Assert.Contains("Comprehensive", fetched.MetadataJson);

        Assert.NotNull(fetched.Images);
        Assert.Equal(2, fetched.Images.Count);
        Assert.Equal(1, fetched.Images[0].DisplayOrder);
        Assert.True(fetched.Images[0].IsPrimary);
        Assert.Contains($"vehicles/{createdId}/01_", fetched.Images[0].ImageUrl);
        Assert.Equal(2, fetched.Images[1].DisplayOrder);
        Assert.False(fetched.Images[1].IsPrimary);
        Assert.Contains($"vehicles/{createdId}/02_", fetched.Images[1].ImageUrl);

        // Staging prefix must be purged, while 2 permanent objects remain under vehicles/{createdId}/
        Assert.DoesNotContain(_s3Store.Keys, k => k.StartsWith($"staging/{batchId}/"));
        Assert.Equal(2, _s3Store.Keys.Count(k => k.StartsWith($"vehicles/{createdId}/")));
    }

    [Fact]
    public async Task CommitEndpoint_SkipsDuplicateVinOrStockNumber_CleanlyWithWarning()
    {
        Guid batch1 = Guid.NewGuid();
        string k1 = $"staging/{batch1}/cand-0001/01.jpg";
        _s3Store[k1] = new StoredS3Entry(k1, "image/jpeg", ServerSideEncryptionMethod.AES256, 1024);

        await _client.PostAsJsonAsync("/api/vehicles/import/commit", new CommitStagedBatchRequest(
            batch1,
            [
                new CommitStagedVehicleItem
                {
                    Make = "BMW", Model = "M3", Variant = "Competition", Year = 2025,
                    VinOrStockNumber = "VIN-DUP-001",
                    Images = [new CommitStagedImageItem { StagingKey = k1, DisplayOrder = 1, IsPrimary = true, Width = 800, Height = 600, SizeBytes = 1024 }]
                }
            ]));

        Guid batch2 = Guid.NewGuid();
        string k2 = $"staging/{batch2}/cand-0001/01.jpg";
        string k3 = $"staging/{batch2}/cand-0002/01.jpg";
        _s3Store[k2] = new StoredS3Entry(k2, "image/jpeg", ServerSideEncryptionMethod.AES256, 1024);
        _s3Store[k3] = new StoredS3Entry(k3, "image/jpeg", ServerSideEncryptionMethod.AES256, 1024);

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles/import/commit", new CommitStagedBatchRequest(
            batch2,
            [
                new CommitStagedVehicleItem
                {
                    Make = "BMW", Model = "M3", Variant = "Competition", Year = 2025,
                    VinOrStockNumber = " vin-dup-001 ",
                    Images = [new CommitStagedImageItem { StagingKey = k2, DisplayOrder = 1, IsPrimary = true, Width = 800, Height = 600, SizeBytes = 1024 }]
                },
                new CommitStagedVehicleItem
                {
                    Make = "Audi", Model = "RS6", Variant = "Avant", Year = 2025,
                    VinOrStockNumber = "VIN-UNIQUE-002",
                    Images = [new CommitStagedImageItem { StagingKey = k3, DisplayOrder = 1, IsPrimary = true, Width = 800, Height = 600, SizeBytes = 1024 }]
                }
            ]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CommitStagedBatchResponse>();
        Assert.NotNull(body);
        Assert.Equal(1, body.CommittedCount);
        Assert.Equal(1, body.SkippedCount);
        Assert.Single(body.CreatedVehicleIds);
        Assert.Contains(body.Warnings, w => w.Contains("vin-dup-001", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CommitEndpoint_DbPersistenceFailure_ExecutesCompensatingS3DeleteAndPreservesStaging()
    {
        Guid batchId = Guid.NewGuid();
        string key = $"staging/{batchId}/cand-0001/01.jpg";
        _s3Store[key] = new StoredS3Entry(key, "image/jpeg", ServerSideEncryptionMethod.AES256, 2048);

        _simulateDbFailure = true;

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles/import/commit", new CommitStagedBatchRequest(
            batchId,
            [
                new CommitStagedVehicleItem
                {
                    Make = "Mercedes-Benz", Model = "AMG GT", Variant = "63", Year = 2025,
                    VinOrStockNumber = "VIN-ROLLBACK-1",
                    Images = [new CommitStagedImageItem { StagingKey = key, DisplayOrder = 1, IsPrimary = true, Width = 800, Height = 600, SizeBytes = 2048 }]
                }
            ]));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        // Compensating rollback must leave zero orphaned permanent objects under vehicles/
        Assert.DoesNotContain(_s3Store.Keys, k => k.StartsWith("vehicles/"));
        // Staging key remains intact for user retry
        Assert.True(_s3Store.ContainsKey(key));
    }

    [Fact]
    public async Task ExportEndpoint_ReturnsSanitizedXlsxWithDynamicMetadataColumnsAndFormulaInjectionGuard()
    {
        Guid batchId = Guid.NewGuid();
        string k1 = $"staging/{batchId}/cand-0001/01.jpg";
        string k2 = $"staging/{batchId}/cand-0001/02.jpg";
        _s3Store[k1] = new StoredS3Entry(k1, "image/jpeg", ServerSideEncryptionMethod.AES256, 1024);
        _s3Store[k2] = new StoredS3Entry(k2, "image/jpeg", ServerSideEncryptionMethod.AES256, 1024);

        HttpResponseMessage commitResp = await _client.PostAsJsonAsync("/api/vehicles/import/commit", new CommitStagedBatchRequest(
            batchId,
            [
                new CommitStagedVehicleItem
                {
                    Make = "Porsche",
                    Model = "Taycan",
                    Variant = "Turbo S",
                    Year = 2025,
                    VinOrStockNumber = "TAYCAN-01",
                    KmRan = 1500,
                    FuelType = "Electric",
                    Transmission = "2-Speed Automatic",
                    AskingPrice = 24500000m,
                    Description = "=SUM(1,2)",
                    Metadata = new Dictionary<string, string>
                    {
                        ["Color"] = "+Frozen Blue",
                        ["Notes"] = "-CMD|'/C calc'!A0",
                        ["Alert"] = "@SUM(A1:A2)"
                    },
                    Images =
                    [
                        new CommitStagedImageItem { StagingKey = k1, DisplayOrder = 1, IsPrimary = true, Width = 1000, Height = 600, SizeBytes = 1024 },
                        new CommitStagedImageItem { StagingKey = k2, DisplayOrder = 2, IsPrimary = false, Width = 1000, Height = 600, SizeBytes = 1024 }
                    ]
                }
            ]));
        Assert.Equal(HttpStatusCode.Created, commitResp.StatusCode);

        HttpResponseMessage exportResponse = await _client.GetAsync("/api/vehicles/export?make=Porsche");
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            exportResponse.Content.Headers.ContentType?.MediaType);

        byte[] bytes = await exportResponse.Content.ReadAsByteArrayAsync();
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);

        IXLWorksheet sheet = wb.Worksheet("Vehicles");
        Assert.NotNull(sheet);

        var headers = new List<string>();
        int lastCol = sheet.Row(1).LastCellUsed()!.Address.ColumnNumber;
        for (int c = 1; c <= lastCol; c++)
        {
            headers.Add(sheet.Cell(1, c).GetString());
        }

        Assert.Contains("Id", headers);
        Assert.Contains("PrimaryImageUrl", headers);
        Assert.Contains("AllImageUrls", headers);
        Assert.Contains("Alert", headers);
        Assert.Contains("Color", headers);
        Assert.Contains("Notes", headers);

        int descCol = headers.IndexOf("Description") + 1;
        int allUrlsCol = headers.IndexOf("AllImageUrls") + 1;
        int colorCol = headers.IndexOf("Color") + 1;
        int notesCol = headers.IndexOf("Notes") + 1;
        int alertCol = headers.IndexOf("Alert") + 1;

        Assert.Equal("'=SUM(1,2)", sheet.Cell(2, descCol).GetString());
        Assert.Equal("'+Frozen Blue", sheet.Cell(2, colorCol).GetString());
        Assert.Equal("'-CMD|'/C calc'!A0", sheet.Cell(2, notesCol).GetString());
        Assert.Equal("'@SUM(A1:A2)", sheet.Cell(2, alertCol).GetString());

        Assert.True(sheet.Cell(2, allUrlsCol).Style.Alignment.WrapText);
        Assert.Contains("\n", sheet.Cell(2, allUrlsCol).GetString());
    }

    private sealed class FailingSaveChangesInterceptor : SaveChangesInterceptor
    {
        private readonly Func<bool> _shouldFail;

        public FailingSaveChangesInterceptor(Func<bool> shouldFail)
        {
            _shouldFail = shouldFail;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_shouldFail())
            {
                throw new DbUpdateException("Simulated DB failure for Phase 5 rollback test.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed record StoredS3Entry(
        string Key,
        string ContentType,
        ServerSideEncryptionMethod? EncryptionMethod,
        long SizeBytes);

    private class Phase5S3Proxy : DispatchProxy
    {
        private ConcurrentDictionary<string, StoredS3Entry> _store = null!;

        public static IAmazonS3 Create(ConcurrentDictionary<string, StoredS3Entry> store)
        {
            object proxy = Create<IAmazonS3, Phase5S3Proxy>();
            ((Phase5S3Proxy)proxy)._store = store;
            return (IAmazonS3)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IAmazonS3.CopyObjectAsync) => HandleCopy((CopyObjectRequest)args![0]!),
                nameof(IAmazonS3.GetPreSignedURLAsync) => HandlePresign((GetPreSignedUrlRequest)args![0]!),
                nameof(IAmazonS3.ListObjectsV2Async) => HandleList((ListObjectsV2Request)args![0]!),
                nameof(IAmazonS3.DeleteObjectsAsync) => HandleDelete((DeleteObjectsRequest)args![0]!),
                _ => throw new NotImplementedException($"Method {targetMethod?.Name} not implemented.")
            };
        }

        private Task<CopyObjectResponse> HandleCopy(CopyObjectRequest req)
        {
            StoredS3Entry src = _store[req.SourceKey];
            _store[req.DestinationKey] = src with
            {
                Key = req.DestinationKey,
                EncryptionMethod = req.ServerSideEncryptionMethod
            };
            return Task.FromResult(new CopyObjectResponse());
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
