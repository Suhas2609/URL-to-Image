using System.Collections.Concurrent;
using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;
using VehicleImage.Api.Storage;

namespace VehicleImage.UnitTests;

public class S3StagingMediaStorageTests
{
    [Fact]
    public async Task StageImageAsync_UploadsWithAes256AndGeneratesPresignedUrl()
    {
        var recorder = new InMemoryS3State();
        IAmazonS3 s3Mock = InMemoryS3Proxy.Create(recorder);

        var options = Options.Create(new AwsS3Options
        {
            BucketName = "unit-staging-bucket",
            Region = "ap-south-1",
            StagingPrefix = "staging",
            PresignedUrlExpiryMinutes = 45
        });

        var storage = new S3StagingMediaStorage(s3Mock, options, NullLogger<S3StagingMediaStorage>.Instance);

        Guid batchId = Guid.NewGuid();
        byte[] imageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        using var stream = new MemoryStream(imageBytes);
        stream.Position = 3; // verify storage rewinds stream before upload

        StagedS3ObjectResult result = await storage.StageImageAsync(
            batchId,
            "cand-0001",
            index: 2,
            validatedImageStream: stream,
            extension: ".jpg",
            contentType: "image/jpeg");

        Assert.StartsWith($"staging/{batchId}/cand-0001/02_", result.StagingKey);
        Assert.EndsWith(".jpg", result.StagingKey);
        Assert.Equal(imageBytes.Length, result.SizeBytes);
        Assert.Equal("image/jpeg", result.ContentType);
        Assert.Contains(result.StagingKey, result.PreviewUrl);
        Assert.StartsWith("https://unit-staging-bucket.s3.ap-south-1.amazonaws.com/", result.PreviewUrl);

        RecordedS3Object stored = Assert.Single(recorder.Objects.Values);
        Assert.Equal("unit-staging-bucket", stored.BucketName);
        Assert.Equal(ServerSideEncryptionMethod.AES256, stored.EncryptionMethod);
        Assert.Equal("image/jpeg", stored.ContentType);
        Assert.Equal(imageBytes, stored.Bytes);

        GetPreSignedUrlRequest presignReq = Assert.Single(recorder.PresignedRequests);
        Assert.Equal(HttpVerb.GET, presignReq.Verb);
        Assert.Equal(result.StagingKey, presignReq.Key);
    }

    [Fact]
    public async Task DeleteBatchStagingAsync_PaginatesAndDeletesAllObjectsUnderBatchPrefix()
    {
        var recorder = new InMemoryS3State();
        IAmazonS3 s3Mock = InMemoryS3Proxy.Create(recorder);

        var options = Options.Create(new AwsS3Options
        {
            BucketName = "unit-staging-bucket",
            StagingPrefix = "staging"
        });

        var storage = new S3StagingMediaStorage(s3Mock, options, NullLogger<S3StagingMediaStorage>.Instance);

        Guid batchId = Guid.NewGuid();
        Guid otherBatchId = Guid.NewGuid();

        recorder.SeedObject($"staging/{batchId}/cand-0001/01_a.jpg", [1, 2]);
        recorder.SeedObject($"staging/{batchId}/cand-0002/01_b.png", [3, 4]);
        recorder.SeedObject($"staging/{otherBatchId}/cand-0001/01_keep.jpg", [5, 6]);

        await storage.DeleteBatchStagingAsync(batchId);

        Assert.Single(recorder.Objects);
        Assert.Contains($"staging/{otherBatchId}/cand-0001/01_keep.jpg", recorder.Objects.Keys);
    }

    [Fact]
    public async Task PromoteStagedImageAsync_CopiesToVehiclesPrefixWithAes256AndPreservesExtension()
    {
        var recorder = new InMemoryS3State();
        IAmazonS3 s3Mock = InMemoryS3Proxy.Create(recorder);

        var options = Options.Create(new AwsS3Options
        {
            BucketName = "unit-staging-bucket",
            Region = "ap-south-1",
            StagingPrefix = "staging",
            VehiclesPrefix = "vehicles",
            PresignedUrlExpiryMinutes = 60
        });

        var storage = new S3StagingMediaStorage(s3Mock, options, NullLogger<S3StagingMediaStorage>.Instance);

        Guid batchId = Guid.NewGuid();
        Guid vehicleId = Guid.NewGuid();
        string stagingKey = $"staging/{batchId}/cand-0001/01_abc123.webp";
        recorder.SeedObject(stagingKey, [0x52, 0x49, 0x46, 0x46]);

        PromotedS3ObjectResult result = await storage.PromoteStagedImageAsync(
            stagingKey,
            vehicleId,
            displayOrder: 1);

        Assert.StartsWith($"vehicles/{vehicleId}/01_", result.PermKey);
        Assert.EndsWith(".webp", result.PermKey);
        Assert.Contains(result.PermKey, result.PermUrl);

        RecordedS3Object copied = recorder.Objects[result.PermKey];
        Assert.Equal(ServerSideEncryptionMethod.AES256, copied.EncryptionMethod);
        Assert.Equal([0x52, 0x49, 0x46, 0x46], copied.Bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("vehicles/some-id/01.jpg")]
    [InlineData("staging/../vehicles/01.jpg")]
    [InlineData("staging\\batch\\01.jpg")]
    public async Task PromoteStagedImageAsync_InvalidOrTraversalKey_ThrowsValidationException(string badKey)
    {
        var recorder = new InMemoryS3State();
        IAmazonS3 s3Mock = InMemoryS3Proxy.Create(recorder);

        var storage = new S3StagingMediaStorage(
            s3Mock,
            Options.Create(new AwsS3Options { BucketName = "unit-staging-bucket" }),
            NullLogger<S3StagingMediaStorage>.Instance);

        await Assert.ThrowsAsync<System.ComponentModel.DataAnnotations.ValidationException>(() =>
            storage.PromoteStagedImageAsync(badKey, Guid.NewGuid(), 1));
    }

    [Fact]
    public async Task DeletePromotedKeysAsync_RemovesSuppliedKeysBestEffort()
    {
        var recorder = new InMemoryS3State();
        IAmazonS3 s3Mock = InMemoryS3Proxy.Create(recorder);
        var storage = new S3StagingMediaStorage(
            s3Mock,
            Options.Create(new AwsS3Options { BucketName = "unit-staging-bucket" }),
            NullLogger<S3StagingMediaStorage>.Instance);

        recorder.SeedObject("vehicles/v1/01.jpg", [1]);
        recorder.SeedObject("vehicles/v1/02.jpg", [2]);
        recorder.SeedObject("vehicles/v2/01.jpg", [3]);

        await storage.DeletePromotedKeysAsync(["vehicles/v1/01.jpg", "vehicles/v1/02.jpg"]);

        Assert.Single(recorder.Objects);
        Assert.True(recorder.Objects.ContainsKey("vehicles/v2/01.jpg"));
    }

    public sealed record RecordedS3Object(
        string BucketName,
        string Key,
        string ContentType,
        ServerSideEncryptionMethod? EncryptionMethod,
        byte[] Bytes);

    public sealed class InMemoryS3State
    {
        public ConcurrentDictionary<string, RecordedS3Object> Objects { get; } = new(StringComparer.Ordinal);
        public ConcurrentBag<GetPreSignedUrlRequest> PresignedRequests { get; } = [];

        public void SeedObject(string key, byte[] bytes)
        {
            Objects[key] = new RecordedS3Object("unit-staging-bucket", key, "image/jpeg", ServerSideEncryptionMethod.AES256, bytes);
        }
    }

    public class InMemoryS3Proxy : DispatchProxy
    {
        private InMemoryS3State _state = null!;

        public static IAmazonS3 Create(InMemoryS3State state)
        {
            object proxy = Create<IAmazonS3, InMemoryS3Proxy>();
            ((InMemoryS3Proxy)proxy)._state = state;
            return (IAmazonS3)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IAmazonS3.PutObjectAsync) => HandlePut((PutObjectRequest)args![0]!),
                nameof(IAmazonS3.CopyObjectAsync) => HandleCopy((CopyObjectRequest)args![0]!),
                nameof(IAmazonS3.GetPreSignedURLAsync) => HandlePresign((GetPreSignedUrlRequest)args![0]!),
                nameof(IAmazonS3.ListObjectsV2Async) => HandleList((ListObjectsV2Request)args![0]!),
                nameof(IAmazonS3.DeleteObjectsAsync) => HandleDelete((DeleteObjectsRequest)args![0]!),
                _ => throw new NotImplementedException($"Method {targetMethod?.Name} is not implemented in InMemoryS3Proxy.")
            };
        }

        private Task<PutObjectResponse> HandlePut(PutObjectRequest req)
        {
            using var ms = new MemoryStream();
            req.InputStream.CopyTo(ms);
            _state.Objects[req.Key] = new RecordedS3Object(
                req.BucketName,
                req.Key,
                req.ContentType,
                req.ServerSideEncryptionMethod,
                ms.ToArray());
            return Task.FromResult(new PutObjectResponse());
        }

        private Task<CopyObjectResponse> HandleCopy(CopyObjectRequest req)
        {
            RecordedS3Object source = _state.Objects[req.SourceKey];
            _state.Objects[req.DestinationKey] = source with
            {
                BucketName = req.DestinationBucket,
                Key = req.DestinationKey,
                EncryptionMethod = req.ServerSideEncryptionMethod
            };
            return Task.FromResult(new CopyObjectResponse());
        }

        private Task<string> HandlePresign(GetPreSignedUrlRequest req)
        {
            _state.PresignedRequests.Add(req);
            return Task.FromResult($"https://{req.BucketName}.s3.ap-south-1.amazonaws.com/{req.Key}?X-Amz-Expires=2700");
        }

        private Task<ListObjectsV2Response> HandleList(ListObjectsV2Request req)
        {
            var matching = _state.Objects.Keys
                .Where(k => k.StartsWith(req.Prefix ?? string.Empty, StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

            // Simulate multi-page pagination when more than 1 object matches on first call
            int offset = int.TryParse(req.ContinuationToken, out int parsed) ? parsed : 0;
            const int pageSize = 1;
            var page = matching.Skip(offset).Take(pageSize).Select(k => new S3Object { Key = k }).ToList();
            bool hasMore = offset + page.Count < matching.Count;

            return Task.FromResult(new ListObjectsV2Response
            {
                S3Objects = page,
                IsTruncated = hasMore,
                NextContinuationToken = hasMore ? (offset + page.Count).ToString() : null
            });
        }

        private Task<DeleteObjectsResponse> HandleDelete(DeleteObjectsRequest req)
        {
            foreach (KeyVersion kv in req.Objects ?? [])
            {
                _state.Objects.TryRemove(kv.Key, out _);
            }
            return Task.FromResult(new DeleteObjectsResponse());
        }
    }
}
