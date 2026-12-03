using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FolderSyncEr.Server.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.IntegrationTests;

public class S3BlobStorageServiceTests
{
    [Fact]
    public void Constructor_ThrowsWhenBucketNameMissing()
    {
        var missingBucket = Options.Create(new StorageOptions
        {
            Provider = "S3",
            S3 = new S3StorageOptions { BucketName = "" }
        });

        Assert.Throws<InvalidOperationException>(() =>
            new S3BlobStorageService(missingBucket, NullLogger<S3BlobStorageService>.Instance));
    }

    [Fact]
    public async Task S3BlobStorageService_StageCommitReadCopyDelete_HonorsKeyPrefixAndCleansTemp()
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "foldersyncer_s3_unit_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fakeClient = new FakeAmazonS3Client();
            var objects = fakeClient.Objects;
            var options = new StorageOptions
            {
                Provider = "S3",
                TempPath = stagingRoot,
                S3 = new S3StorageOptions
                {
                    BucketName = "my-sync-bucket",
                    KeyPrefix = "/prod/blobs/"
                }
            };

            using var s3 = new S3BlobStorageService(fakeClient, ownsClient: false, options, NullLogger<S3BlobStorageService>.Instance);
            Assert.Equal("S3", s3.ProviderName);

            // 1. Stage & Abort cleans up local temp without calling S3
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("aborted")))
            {
                var aborted = await s3.StageUploadAsync("alice", ms, 1024 * 1024);
                await s3.AbortTempUploadAsync(aborted.TempHandle);
                Assert.Empty(objects);
                Assert.Empty(Directory.EnumerateFiles(Path.Combine(stagingRoot, "alice", ".tmp")));
            }

            // 2. Stage & Commit uploads to prefixed key and deletes local temp
            var payload = Encoding.UTF8.GetBytes("hello S3-compatible object storage");
            TempUploadResult staged;
            using (var ms = new MemoryStream(payload))
            {
                staged = await s3.StageUploadAsync("alice", ms, 1024 * 1024);
            }

            var blobKey = await s3.CommitBlobAsync("alice", "cd987654", 1, staged.TempHandle);
            Assert.Equal("alice/cd/cd987654/1.blob", blobKey);
            Assert.True(objects.ContainsKey("my-sync-bucket/prod/blobs/alice/cd/cd987654/1.blob"));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(stagingRoot, "alice", ".tmp")));

            // 3. OpenReadAsync reads back content with SupportsRangeProcessing = false
            await using (var read = await s3.OpenReadAsync(blobKey))
            {
                Assert.NotNull(read);
                Assert.False(read!.SupportsRangeProcessing);
                Assert.Equal(payload.Length, read.ContentLength);
                using var copy = new MemoryStream();
                await read.Content.CopyToAsync(copy);
                Assert.Equal(payload, copy.ToArray());
            }

            // 4. CopyBlobAsync performs server-side copy; missing source returns null
            var v2Key = await s3.CopyBlobAsync("alice", "cd987654", 2, blobKey);
            Assert.Equal("alice/cd/cd987654/2.blob", v2Key);
            Assert.True(objects.ContainsKey("my-sync-bucket/prod/blobs/alice/cd/cd987654/2.blob"));
            Assert.Null(await s3.CopyBlobAsync("alice", "cd987654", 3, "alice/cd/cd987654/99.blob"));

            // 5. Space info is null (unbounded object storage)
            Assert.Null(await s3.GetSpaceInfoAsync());

            // 6. DeleteBlobAsync removes object and is idempotent
            await s3.DeleteBlobAsync(blobKey);
            await s3.DeleteBlobAsync(blobKey); // idempotent
            Assert.Null(await s3.OpenReadAsync(blobKey));
            Assert.Single(objects); // v2 still present
        }
        finally
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
    }

    /// <summary>
    /// Lightweight <see cref="AmazonS3Client"/> subclass overriding the 4 S3 operations used by
    /// <see cref="S3BlobStorageService"/> in memory without external mocking dependencies.
    /// </summary>
    private sealed class FakeAmazonS3Client : AmazonS3Client
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new();

        public FakeAmazonS3Client()
            : base(new BasicAWSCredentials("test-key", "test-secret"), new AmazonS3Config
            {
                ServiceURL = "http://localhost:9000",
                ForcePathStyle = true
            })
        {
        }

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await request.InputStream.CopyToAsync(ms, cancellationToken);
            Objects[$"{request.BucketName}/{request.Key}"] = ms.ToArray();
            return new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK };
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            if (!Objects.TryGetValue($"{request.BucketName}/{request.Key}", out var bytes))
            {
                return Task.FromException<GetObjectResponse>(
                    new AmazonS3Exception("Not found") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" });
            }

            var response = new GetObjectResponse
            {
                BucketName = request.BucketName,
                Key = request.Key,
                ResponseStream = new MemoryStream(bytes, writable: false),
                ContentLength = bytes.LongLength,
                HttpStatusCode = HttpStatusCode.OK
            };
            response.Headers.ContentLength = bytes.LongLength;
            return Task.FromResult(response);
        }

        public override Task<CopyObjectResponse> CopyObjectAsync(CopyObjectRequest request, CancellationToken cancellationToken = default)
        {
            if (!Objects.TryGetValue($"{request.SourceBucket}/{request.SourceKey}", out var bytes))
            {
                return Task.FromException<CopyObjectResponse>(
                    new AmazonS3Exception("Not found") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" });
            }

            Objects[$"{request.DestinationBucket}/{request.DestinationKey}"] = bytes.ToArray();
            return Task.FromResult(new CopyObjectResponse { HttpStatusCode = HttpStatusCode.OK });
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken cancellationToken = default)
        {
            Objects.TryRemove($"{request.BucketName}/{request.Key}", out _);
            return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
        }
    }
}
