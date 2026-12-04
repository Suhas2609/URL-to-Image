using System.ComponentModel.DataAnnotations;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.DTOs.Vehicles;
using VehicleImage.Api.Models;

namespace VehicleImage.Api.Storage;

public sealed class S3StagingMediaStorage : IStagingMediaStorage
{
    private readonly IAmazonS3 _s3Client;
    private readonly AwsS3Options _options;
    private readonly ILogger<S3StagingMediaStorage> _logger;

    public S3StagingMediaStorage(
        IAmazonS3 s3Client,
        IOptions<AwsS3Options> options,
        ILogger<S3StagingMediaStorage> logger)
    {
        _s3Client = s3Client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<StagedS3ObjectResult> StageImageAsync(
        Guid batchId,
        string candidateId,
        int index,
        Stream validatedImageStream,
        string extension,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validatedImageStream);

        string prefix = _options.StagingPrefix.Trim('/');
        string normalizedExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : $".{extension.ToLowerInvariant()}";
        string stagingKey = $"{prefix}/{batchId}/{candidateId}/{index:D2}_{Guid.NewGuid():N}{normalizedExt}";

        if (validatedImageStream.CanSeek)
        {
            validatedImageStream.Position = 0;
        }

        long sizeBytes = validatedImageStream.CanSeek ? validatedImageStream.Length : 0;

        var putRequest = new PutObjectRequest
        {
            BucketName = _options.BucketName,
            Key = stagingKey,
            InputStream = validatedImageStream,
            ContentType = contentType,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
            AutoCloseStream = false
        };

        await _s3Client.PutObjectAsync(putRequest, cancellationToken);

        var preSignRequest = new GetPreSignedUrlRequest
        {
            BucketName = _options.BucketName,
            Key = stagingKey,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(_options.PresignedUrlExpiryMinutes)
        };

        string previewUrl = await _s3Client.GetPreSignedURLAsync(preSignRequest);

        _logger.LogDebug(
            "Staged image to S3 bucket '{Bucket}' key '{Key}' ({SizeBytes} bytes, AES256).",
            _options.BucketName,
            stagingKey,
            sizeBytes);

        return new StagedS3ObjectResult(
            StagingKey: stagingKey,
            PreviewUrl: previewUrl,
            SizeBytes: sizeBytes,
            ContentType: contentType);
    }

    public async Task DeleteBatchStagingAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        string prefix = _options.StagingPrefix.Trim('/');
        string batchPrefix = $"{prefix}/{batchId}/";
        string? continuationToken = null;
        var keysToDelete = new List<KeyVersion>();

        do
        {
            var listRequest = new ListObjectsV2Request
            {
                BucketName = _options.BucketName,
                Prefix = batchPrefix,
                ContinuationToken = continuationToken
            };

            ListObjectsV2Response listResponse = await _s3Client.ListObjectsV2Async(listRequest, cancellationToken);
            if (listResponse.S3Objects is { Count: > 0 })
            {
                foreach (S3Object obj in listResponse.S3Objects)
                {
                    keysToDelete.Add(new KeyVersion { Key = obj.Key });
                }
            }

            continuationToken = listResponse.IsTruncated == true ? listResponse.NextContinuationToken : null;
        }
        while (!string.IsNullOrEmpty(continuationToken));

        foreach (KeyVersion[] chunk in keysToDelete.Chunk(1000))
        {
            var deleteRequest = new DeleteObjectsRequest
            {
                BucketName = _options.BucketName,
                Objects = chunk.ToList()
            };

            await _s3Client.DeleteObjectsAsync(deleteRequest, cancellationToken);
        }

        _logger.LogInformation(
            "Deleted {DeletedCount} staged S3 object(s) under '{Prefix}' in bucket '{Bucket}'.",
            keysToDelete.Count,
            batchPrefix,
            _options.BucketName);
    }

    public async Task<PromotedS3ObjectResult> PromoteStagedImageAsync(
        string stagingKey,
        Guid vehicleId,
        int displayOrder,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stagingKey))
        {
            throw new ValidationException("StagingKey must not be empty.");
        }

        string stagingPrefix = $"{_options.StagingPrefix.Trim('/')}/";
        if (!stagingKey.StartsWith(stagingPrefix, StringComparison.Ordinal) ||
            stagingKey.Contains("..", StringComparison.Ordinal) ||
            stagingKey.Contains('\\', StringComparison.Ordinal))
        {
            throw new ValidationException(
                $"Invalid StagingKey '{stagingKey}': must start with '{stagingPrefix}' and must not contain path traversal segments.");
        }

        string extension = Path.GetExtension(stagingKey);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".jpg";
        }
        else
        {
            extension = extension.ToLowerInvariant();
        }

        string vehiclesPrefix = _options.VehiclesPrefix.Trim('/');
        string permKey = $"{vehiclesPrefix}/{vehicleId}/{displayOrder:D2}_{Guid.NewGuid():N}{extension}";

        var copyRequest = new CopyObjectRequest
        {
            SourceBucket = _options.BucketName,
            SourceKey = stagingKey,
            DestinationBucket = _options.BucketName,
            DestinationKey = permKey,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256
        };

        await _s3Client.CopyObjectAsync(copyRequest, cancellationToken);

        var preSignRequest = new GetPreSignedUrlRequest
        {
            BucketName = _options.BucketName,
            Key = permKey,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(_options.PresignedUrlExpiryMinutes)
        };

        string permUrl = await _s3Client.GetPreSignedURLAsync(preSignRequest);

        _logger.LogDebug(
            "Promoted staged image '{StagingKey}' -> '{PermKey}' in bucket '{Bucket}' (AES256).",
            stagingKey,
            permKey,
            _options.BucketName);

        return new PromotedS3ObjectResult(PermKey: permKey, PermUrl: permUrl);
    }

    public async Task<Stream> OpenPromotedImageAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        string vehiclesPrefix = $"{_options.VehiclesPrefix.Trim('/')}/";
        if (string.IsNullOrWhiteSpace(storageKey) ||
            !storageKey.StartsWith(vehiclesPrefix, StringComparison.Ordinal) ||
            storageKey.Contains("..", StringComparison.Ordinal) ||
            storageKey.Contains('\\', StringComparison.Ordinal))
        {
            throw new ValidationException(
                $"Invalid promoted image key '{storageKey}': must start with '{vehiclesPrefix}' and must not contain path traversal segments.");
        }

        GetObjectResponse response;
        try
        {
            response = await _s3Client.GetObjectAsync(
                new GetObjectRequest
                {
                    BucketName = _options.BucketName,
                    Key = storageKey
                },
                cancellationToken);
        }
        catch (AmazonS3Exception ex) when (
            ex.StatusCode == HttpStatusCode.NotFound ||
            string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.Ordinal))
        {
            throw new FileNotFoundException("Promoted S3 image was not found.", storageKey, ex);
        }

        return new OwnedS3ResponseStream(response);
    }

    public async Task DeletePromotedKeysAsync(
        IEnumerable<string> promotedKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(promotedKeys);

        List<KeyVersion> keys = promotedKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .Select(k => new KeyVersion { Key = k })
            .ToList();

        if (keys.Count == 0)
        {
            return;
        }

        foreach (KeyVersion[] chunk in keys.Chunk(1000))
        {
            try
            {
                var deleteRequest = new DeleteObjectsRequest
                {
                    BucketName = _options.BucketName,
                    Objects = chunk.ToList()
                };
                await _s3Client.DeleteObjectsAsync(deleteRequest, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Best-effort S3 rollback delete failed for {Count} promoted key(s) in bucket '{Bucket}'.",
                    chunk.Length,
                    _options.BucketName);
            }
        }
    }

    private sealed class OwnedS3ResponseStream : Stream
    {
        private GetObjectResponse? _response;

        public OwnedS3ResponseStream(GetObjectResponse response)
        {
            _response = response;
        }

        private Stream Inner => _response?.ResponseStream
            ?? throw new ObjectDisposedException(nameof(OwnedS3ResponseStream));

        public override bool CanRead => _response is not null && Inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            Inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                    Interlocked.Exchange(ref _response, null)?.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _response, null)?.Dispose();
            return base.DisposeAsync();
        }
    }
}