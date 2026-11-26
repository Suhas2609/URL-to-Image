using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Data;
using VehicleImage.Api.DTOs.Images;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Exceptions;

namespace VehicleImage.IntegrationTests;

public class MultiImageAndDriveApiTests : IAsyncLifetime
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
    public async Task CreateVehicle_MultipleDirectUrls_StoresAllValidImagesOrderedByHighestResolutionFirst()
    {
        var request = new CreateVehicleRequest
        {
            Make = "Porsche",
            Model = "Taycan",
            Year = 2026,
            ImageUrls =
            [
                _supplier.Url("/fixtures/images/valid-car.webp"),  // 640x400 = 256,000
                _supplier.Url("/fixtures/images/large-car.jpg"),   // 1280x800 = 1,024,000
                _supplier.Url("/fixtures/images/medium-car.png")   // 800x500 = 400,000
            ]
        };

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = (await response.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        Assert.Equal(3, created.SubmittedSourceCount);
        Assert.Equal(3, created.TotalDiscovered);
        Assert.Equal(3, created.SuccessfulCount);
        Assert.Equal(0, created.FailedCount);
        Assert.Equal(0, created.SkippedCount);

        var vehicle = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Assert.NotNull(vehicle.Images);
        Assert.Equal(3, vehicle.Images.Count);

        // Highest resolution first: 1280x800 -> 800x500 -> 640x400
        Assert.Equal(1280, vehicle.Images[0].Width);
        Assert.Equal(800, vehicle.Images[0].Height);
        Assert.Equal(1_024_000, vehicle.Images[0].TotalPixels);
        Assert.Equal(800, vehicle.Images[1].Width);
        Assert.Equal(500, vehicle.Images[1].Height);
        Assert.Equal(640, vehicle.Images[2].Width);
        Assert.Equal(400, vehicle.Images[2].Height);

        // Top-level summary matches highest resolution image
        Assert.Equal(vehicle.Images[0].Id, vehicle.ImageId);
        Assert.Equal(1280, vehicle.Width);
    }

    [Fact]
    public async Task CreateVehicle_ImageUrlAndImageUrlsCombined_DeduplicatesAndRespects10SourceLimit()
    {
        // Duplicate URL appears in both ImageUrl and ImageUrls -> deduplicated to 2 unique URLs
        var validCombined = new CreateVehicleRequest
        {
            Make = "BMW",
            Model = "i5",
            Year = 2026,
            ImageUrl = _supplier.Url("/fixtures/images/large-car.jpg"),
            ImageUrls =
            [
                _supplier.Url("/fixtures/images/large-car.jpg"),
                _supplier.Url("/fixtures/images/medium-car.png")
            ]
        };

        HttpResponseMessage okResp = await _client.PostAsJsonAsync("/api/vehicles", validCombined);
        Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
        var created = (await okResp.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        Assert.Equal(2, created.SubmittedSourceCount);
        Assert.Equal(2, created.SuccessfulCount);

        // 11 unique URLs -> 400 Validation Failed
        var tooMany = new CreateVehicleRequest
        {
            Make = "BMW",
            Model = "i7",
            Year = 2026,
            ImageUrls = Enumerable.Range(1, 11)
                .Select(i => _supplier.Url($"/fixtures/images/valid-car.jpg?v={i}"))
                .ToList()
        };

        HttpResponseMessage badResp = await _client.PostAsJsonAsync("/api/vehicles", tooMany);
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
    }

    [Fact]
    public async Task CreateVehicle_MultipleDirectUrlsWithPartialFailure_PreservesValidImagesAndReportsFailure()
    {
        var request = new CreateVehicleRequest
        {
            Make = "Audi",
            Model = "e-tron GT",
            Year = 2026,
            ImageUrls =
            [
                _supplier.Url("/fixtures/images/valid-car.jpg"),
                _supplier.Url("/fixtures/images/corrupted.jpg"),
                _supplier.Url("/fixtures/images/valid-car.png")
            ]
        };

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = (await response.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        Assert.Equal(3, created.SubmittedSourceCount);
        Assert.Equal(3, created.TotalDiscovered);
        Assert.Equal(2, created.SuccessfulCount);
        Assert.Equal(1, created.FailedCount);
        Assert.NotNull(created.Failures);
        Assert.Single(created.Failures);
        Assert.Equal(ErrorCodes.ImageDecodeFailed, created.Failures[0].ErrorCode);
    }

    [Fact]
    public async Task AddImages_ToExistingVehicle_AddsImagesAndPreservesExistingOnFailure()
    {
        var createReq = new CreateVehicleRequest
        {
            Make = "Mercedes",
            Model = "AMG GT",
            Year = 2026,
            ImageUrl = _supplier.Url("/fixtures/images/valid-car.jpg")
        };
        var createResp = await _client.PostAsJsonAsync("/api/vehicles", createReq);
        var created = (await createResp.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;

        // Failed add (all sources invalid) -> 422 and existing image untouched
        var badAddResp = await _client.PostAsJsonAsync(
            $"/api/vehicles/{created.VehicleId}/images",
            new AddVehicleImagesRequest { ImageUrl = _supplier.Url("/fixtures/images/corrupted.jpg") });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badAddResp.StatusCode);

        var afterBadAdd = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Assert.Single(afterBadAdd.Images!);

        // Valid add -> now 2 images ordered by resolution
        var goodAddResp = await _client.PostAsJsonAsync(
            $"/api/vehicles/{created.VehicleId}/images",
            new AddVehicleImagesRequest { ImageUrl = _supplier.Url("/fixtures/images/large-car.jpg") });
        Assert.Equal(HttpStatusCode.OK, goodAddResp.StatusCode);

        var added = (await goodAddResp.Content.ReadFromJsonAsync<AddVehicleImagesResponse>())!;
        Assert.Equal(1, added.SuccessfulCount);
        Assert.Equal(2, added.Vehicle.Images!.Count);
        Assert.Equal(1280, added.Vehicle.Images[0].Width);
    }

    [Fact]
    public async Task ReplaceSpecificImage_InMultiImageVehicle_ReplacesOnlyTargetImage()
    {
        var createResp = await _client.PostAsJsonAsync("/api/vehicles", new CreateVehicleRequest
        {
            Make = "Ferrari",
            Model = "SF90",
            Year = 2026,
            ImageUrls =
            [
                _supplier.Url("/fixtures/images/large-car.jpg"),
                _supplier.Url("/fixtures/images/valid-car.png")
            ]
        });
        var created = (await createResp.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        var vehicleBefore = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Guid primaryId = vehicleBefore.Images![0].Id;
        Guid secondaryId = vehicleBefore.Images[1].Id;

        // Replace secondary image only
        var replaceResp = await _client.PutAsJsonAsync(
            $"/api/vehicles/{created.VehicleId}/images/{secondaryId}",
            new ReplaceVehicleImageRequest { ImageUrl = _supplier.Url("/fixtures/images/valid-car.webp") });
        Assert.Equal(HttpStatusCode.OK, replaceResp.StatusCode);

        var vehicleAfter = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Assert.Equal(2, vehicleAfter.Images!.Count);
        Assert.Contains(vehicleAfter.Images, i => i.Id == primaryId);
        Assert.DoesNotContain(vehicleAfter.Images, i => i.Id == secondaryId);
        Assert.Contains(vehicleAfter.Images, i => i.Format == "WebP");

        // Primary image still serves 200; replaced secondary returns 404
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/images/{primaryId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/images/{secondaryId}")).StatusCode);
    }

    [Fact]
    public async Task DeleteSpecificImage_LeavesOtherImagesIntactAndAllowsZeroImages()
    {
        var createResp = await _client.PostAsJsonAsync("/api/vehicles", new CreateVehicleRequest
        {
            Make = "Rivian",
            Model = "R1S",
            Year = 2026,
            ImageUrls =
            [
                _supplier.Url("/fixtures/images/large-car.jpg"),
                _supplier.Url("/fixtures/images/valid-car.png")
            ]
        });
        var created = (await createResp.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        var vehicle = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Guid firstId = vehicle.Images![0].Id;
        Guid secondId = vehicle.Images[1].Id;

        // Delete first image
        var del1 = await _client.DeleteAsync($"/api/vehicles/{created.VehicleId}/images/{firstId}");
        Assert.Equal(HttpStatusCode.OK, del1.StatusCode);
        var afterDel1 = (await del1.Content.ReadFromJsonAsync<VehicleResponse>())!;
        Assert.Single(afterDel1.Images!);
        Assert.Equal(secondId, afterDel1.Images![0].Id);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/images/{firstId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/images/{secondId}")).StatusCode);

        // Delete last remaining image -> vehicle still exists with 0 images
        var del2 = await _client.DeleteAsync($"/api/vehicles/{created.VehicleId}/images/{secondId}");
        Assert.Equal(HttpStatusCode.OK, del2.StatusCode);
        var afterDel2 = (await del2.Content.ReadFromJsonAsync<VehicleResponse>())!;
        Assert.Empty(afterDel2.Images!);
        Assert.Equal("Empty", afterDel2.ImageStatus);
        Assert.Null(afterDel2.ImageId);

        // Storage directory should have no remaining image files
        Assert.Empty(Directory.GetFiles(_factory.TempStorageRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CreateVehicle_GoogleDriveSingleFile_UsesDriveApiV3AndPersistsOriginalFileName()
    {
        var request = new CreateVehicleRequest
        {
            Make = "Honda",
            Model = "Civic Type R",
            Year = 2026,
            ImageUrl = "https://drive.google.com/file/d/drive-file-valid-jpg-12345/view?usp=sharing"
        };

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = (await response.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        var vehicle = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Assert.Single(vehicle.Images!);
        Assert.Equal("GoogleDrive", vehicle.Images![0].RetrievalStrategy);
        Assert.Equal("front-angle.jpg", vehicle.Images[0].OriginalFileName);
        Assert.Equal(1280, vehicle.Images[0].Width);
        Assert.Equal(800, vehicle.Images[0].Height);
    }

    [Fact]
    public async Task CreateVehicle_GoogleDrivePaginatedFolder_HandlesPaginationSkipsNonImagesAndReportsPartialFailures()
    {
        var request = new CreateVehicleRequest
        {
            Make = "Porsche",
            Model = "911 GT3",
            Year = 2026,
            ImageUrl = "https://drive.google.com/drive/folders/drive-folder-paginated-12345"
        };

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = (await response.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        // Page 1 has 1 valid PNG, 1 PDF (ignored), 1 subfolder (ignored), 1 corrupted JPG (failed)
        // Page 2 has 1 valid large JPG (1280x800), 1 valid WebP (640x400)
        Assert.Equal(4, created.TotalDiscovered);
        Assert.Equal(3, created.SuccessfulCount);
        Assert.Equal(1, created.FailedCount);
        Assert.Equal(0, created.SkippedCount);

        var vehicle = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Assert.Equal(3, vehicle.Images!.Count);
        Assert.Equal("03-front.jpg", vehicle.Images[0].OriginalFileName); // 1280x800 first
        Assert.Equal("01-side.png", vehicle.Images[1].OriginalFileName);  // 800x500 second
        Assert.Equal("04-rear.webp", vehicle.Images[2].OriginalFileName); // 640x400 third
    }

    [Fact]
    public async Task CreateVehicle_GoogleDriveFolderExceeding10Images_EnforcesCapAndReportsSkippedItems()
    {
        var request = new CreateVehicleRequest
        {
            Make = "Ford",
            Model = "Bronco",
            Year = 2026,
            ImageUrl = "https://drive.google.com/drive/folders/drive-folder-large-12345"
        };

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/vehicles", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = (await response.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        Assert.Equal(12, created.TotalDiscovered);
        Assert.Equal(10, created.SuccessfulCount);
        Assert.Equal(0, created.FailedCount);
        Assert.Equal(2, created.SkippedCount);
        Assert.NotNull(created.Skipped);
        Assert.Equal(2, created.Skipped.Count);
        Assert.All(created.Skipped, s =>
        {
            Assert.True(s.SkippedDueToLimit);
            Assert.Equal(ErrorCodes.ImageLimitReached, s.ErrorCode);
        });
    }

    [Fact]
    public async Task SqliteMigration_CreatesSchemaAndSupportsMultipleImagesPerVehicle()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"sqlite-mig-test-{Guid.NewGuid():N}.db");
        try
        {
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<SqliteApplicationDbContext>()
                .UseSqlite($"Data Source={tempDb}")
                .Options;

            await using var db = new SqliteApplicationDbContext(options);
            await db.Database.MigrateAsync();

            var vehicleId = Guid.NewGuid();
            db.Vehicles.Add(new VehicleImage.Api.Entities.Vehicle
            {
                Id = vehicleId,
                Make = "Test",
                Model = "Model",
                Year = 2026,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            db.VehicleImages.AddRange(
                new VehicleImage.Api.Entities.VehicleImage
                {
                    Id = Guid.NewGuid(),
                    VehicleId = vehicleId,
                    SourceUrl = "https://example.com/1.jpg",
                    FinalSourceUrl = "https://example.com/1.jpg",
                    StorageKey = "vehicles/2026/11/1.jpg",
                    ContentType = "image/jpeg",
                    FileSize = 100,
                    Width = 800,
                    Height = 600,
                    TotalPixels = 480000,
                    Format = "JPEG",
                    RetrievalStrategy = "Direct",
                    Sha256 = new string('a', 64),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                },
                new VehicleImage.Api.Entities.VehicleImage
                {
                    Id = Guid.NewGuid(),
                    VehicleId = vehicleId,
                    SourceUrl = "https://example.com/2.jpg",
                    FinalSourceUrl = "https://example.com/2.jpg",
                    StorageKey = "vehicles/2026/11/2.jpg",
                    ContentType = "image/jpeg",
                    FileSize = 100,
                    Width = 1280,
                    Height = 800,
                    TotalPixels = 1024000,
                    Format = "JPEG",
                    RetrievalStrategy = "Direct",
                    Sha256 = new string('b', 64),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();

            int count = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .CountAsync(db.VehicleImages, i => i.VehicleId == vehicleId);
            Assert.Equal(2, count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb))
            {
                File.Delete(tempDb);
            }
        }
    }

    [Fact]
    public async Task DeleteVehicle_WithMultipleImages_DeletesVehicleAllImagesAndPhysicalFiles()
    {
        var createResp = await _client.PostAsJsonAsync("/api/vehicles", new CreateVehicleRequest
        {
            Make = "Lucid",
            Model = "Gravity",
            Year = 2026,
            ImageUrls =
            [
                _supplier.Url("/fixtures/images/large-car.jpg"),
                _supplier.Url("/fixtures/images/valid-car.png")
            ]
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<ImageSubmissionResponse>())!;
        var vehicle = (await _client.GetFromJsonAsync<VehicleResponse>($"/api/vehicles/{created.VehicleId}"))!;
        Assert.Equal(2, vehicle.Images!.Count);
        Assert.Equal(2, Directory.GetFiles(_factory.TempStorageRoot, "*", SearchOption.AllDirectories).Length);

        var deleteResp = await _client.DeleteAsync($"/api/vehicles/{created.VehicleId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        // Vehicle and all images now return 404, and all physical files are deleted
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/vehicles/{created.VehicleId}")).StatusCode);
        foreach (var img in vehicle.Images)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(img.ImageUrl)).StatusCode);
        }
        Assert.Empty(Directory.GetFiles(_factory.TempStorageRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DeleteVehicle_UnknownVehicle_Returns404()
    {
        var resp = await _client.DeleteAsync($"/api/vehicles/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }
}
