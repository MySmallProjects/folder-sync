using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.Storage;

/// <summary>
/// S3-compatible object storage implementation of <see cref="IBlobStorageService"/>.
/// Works with AWS S3 as well as MinIO, Cloudflare R2, Backblaze B2, Garage, Ceph, etc.
/// In-flight uploads are staged locally via <see cref="LocalTempUploadStager"/> while computing
/// SHA-256 and checking optimistic concurrency, then uploaded to S3 on commit.
/// </summary>
public sealed class S3BlobStorageService : IBlobStorageService, IDisposable
{
    private const long MultipartThresholdBytes = 64L * 1024 * 1024; // 64 MiB

    private readonly IAmazonS3 _s3Client;
    private readonly bool _ownsClient;
    private readonly string _bucketName;
    private readonly string? _keyPrefix;
    private readonly LocalTempUploadStager _stager;
    private readonly ILogger<S3BlobStorageService> _logger;

    public string ProviderName => "S3";

    public S3BlobStorageService(IOptions<StorageOptions> options, ILogger<S3BlobStorageService> logger)
        : this(CreateS3Client(options.Value.S3), ownsClient: true, options.Value, logger)
    {
    }

    internal S3BlobStorageService(
        IAmazonS3 s3Client,
        bool ownsClient,
        StorageOptions options,
        ILogger<S3BlobStorageService> logger)
    {
        if (string.IsNullOrWhiteSpace(options.S3.BucketName))
        {
            throw new InvalidOperationException("Storage:S3:BucketName must be configured when Storage:Provider is 'S3'.");
        }

        _s3Client = s3Client;
        _ownsClient = ownsClient;
        _bucketName = options.S3.BucketName.Trim();
        _keyPrefix = NormalizePrefix(options.S3.KeyPrefix);
        _logger = logger;
        _stager = new LocalTempUploadStager(LocalTempUploadStager.ResolveDefaultStagingRoot(options), logger);
    }

    public string GetBlobKey(string username, string fileId, long version)
        => BlobKeyHelper.BuildBlobKey(username, fileId, version);

    public Task<TempUploadResult> StageUploadAsync(
        string username,
        Stream inputStream,
        long maxSizeBytes,
        CancellationToken cancellationToken = default)
        => _stager.StageAsync(username, inputStream, maxSizeBytes, cancellationToken);

    public Task AbortTempUploadAsync(string tempHandle, CancellationToken cancellationToken = default)
        => _stager.AbortAsync(tempHandle);

    public async Task<string> CommitBlobAsync(
        string username,
        string fileId,
        long version,
        string tempHandle,
        CancellationToken cancellationToken = default)
    {
        var tempFilePath = _stager.ResolveStagedFilePath(tempHandle);
        if (!File.Exists(tempFilePath))
        {
            throw new FileNotFoundException($"Staged upload file not found for handle '{tempHandle}'.", tempFilePath);
        }

        var blobKey = GetBlobKey(username, fileId, version);
        var objectKey = ToObjectKey(blobKey);
        var fileLength = new FileInfo(tempFilePath).Length;

        try
        {
            if (fileLength > MultipartThresholdBytes)
            {
                using var transferUtility = new TransferUtility(_s3Client);
                var uploadRequest = new TransferUtilityUploadRequest
                {
                    BucketName = _bucketName,
                    Key = objectKey,
                    FilePath = tempFilePath,
                    ContentType = "application/octet-stream",
                    PartSize = 16L * 1024 * 1024
                };
                await transferUtility.UploadAsync(uploadRequest, cancellationToken);
            }
            else
            {
                await using var fileStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                var putRequest = new PutObjectRequest
                {
                    BucketName = _bucketName,
                    Key = objectKey,
                    InputStream = fileStream,
                    ContentType = "application/octet-stream",
                    AutoCloseStream = false
                };
                await _s3Client.PutObjectAsync(putRequest, cancellationToken);
            }

            return blobKey;
        }
        finally
        {
            LocalTempUploadStager.TryDeleteFile(tempFilePath);
        }
    }

    public async Task<string?> CopyBlobAsync(
        string username,
        string fileId,
        long version,
        string sourceBlobKey,
        CancellationToken cancellationToken = default)
    {
        var sourceObjectKey = ToObjectKey(sourceBlobKey);
        var targetBlobKey = GetBlobKey(username, fileId, version);
        var targetObjectKey = ToObjectKey(targetBlobKey);

        try
        {
            var copyRequest = new CopyObjectRequest
            {
                SourceBucket = _bucketName,
                SourceKey = sourceObjectKey,
                DestinationBucket = _bucketName,
                DestinationKey = targetObjectKey
            };

            await _s3Client.CopyObjectAsync(copyRequest, cancellationToken);
            return targetBlobKey;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    public async Task<BlobReadResult?> OpenReadAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var objectKey = ToObjectKey(blobKey);
        try
        {
            var response = await _s3Client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucketName,
                Key = objectKey
            }, cancellationToken);

            var wrappedStream = new S3ResponseStream(response);
            long? contentLength = response.ContentLength >= 0 ? response.ContentLength : null;
            return new BlobReadResult(wrappedStream, contentLength, supportsRangeProcessing: false);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    public async Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var objectKey = ToObjectKey(blobKey);
        try
        {
            await _s3Client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = _bucketName,
                Key = objectKey
            }, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            // Idempotent delete
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete S3 object {Bucket}/{Key}", _bucketName, objectKey);
        }
    }

    public Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<StorageSpaceInfo?>(null);

    public Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default)
        => _stager.CleanupAsync(TimeSpan.FromHours(1), cancellationToken);

    public void Dispose()
    {
        if (_ownsClient)
        {
            _s3Client.Dispose();
        }
    }

    internal string ToObjectKey(string blobKey)
    {
        var normalized = BlobKeyHelper.NormalizeKey(blobKey);
        return string.IsNullOrEmpty(_keyPrefix) ? normalized : $"{_keyPrefix}/{normalized}";
    }

    private static string? NormalizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return null;
        }

        return BlobKeyHelper.NormalizeKey(prefix);
    }

    private static bool IsNotFound(AmazonS3Exception ex)
        => ex.StatusCode == HttpStatusCode.NotFound
           || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
           || string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase);

    private static IAmazonS3 CreateS3Client(S3StorageOptions s3)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = s3.ForcePathStyle
        };

        var region = string.IsNullOrWhiteSpace(s3.Region) ? "us-east-1" : s3.Region.Trim();

        if (!string.IsNullOrWhiteSpace(s3.ServiceUrl))
        {
            config.ServiceURL = s3.ServiceUrl.Trim();
            config.AuthenticationRegion = region;
            // S3-compatible providers (MinIO, R2, B2) may reject default AWS SDK v4 CRC32 trailers
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        }

        if (!string.IsNullOrWhiteSpace(s3.AccessKey) && !string.IsNullOrWhiteSpace(s3.SecretKey))
        {
            var creds = new BasicAWSCredentials(s3.AccessKey, s3.SecretKey);
            return new AmazonS3Client(creds, config);
        }

        return new AmazonS3Client(config);
    }

    /// <summary>
    /// Wraps <see cref="GetObjectResponse.ResponseStream"/> so disposing the stream also disposes
    /// the underlying <see cref="GetObjectResponse"/> and releases the HTTP connection.
    /// </summary>
    private sealed class S3ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;
        private bool _disposed;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    _inner.Dispose();
                    response.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                await _inner.DisposeAsync();
                response.Dispose();
            }
            await base.DisposeAsync();
        }
    }
}
