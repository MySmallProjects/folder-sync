using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FolderSyncEr.Contracts;
using FolderSyncEr.Server.Data;
using FolderSyncEr.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.IntegrationTests;

public class BlobStorageAbstractionTests
{
    [Fact]
    public void BlobKeyHelper_BuildsForwardSlashCanonicalKey_AndRejectsTraversal()
    {
        var key = BlobKeyHelper.BuildBlobKey("alice", "ab123456", 3);
        Assert.Equal("alice/ab/ab123456/3.blob", key);

        // Legacy Windows backslash keys normalize cleanly to forward slashes
        Assert.Equal("alice/ab/ab123456/3.blob", BlobKeyHelper.NormalizeKey(@"alice\ab\ab123456\3.blob"));

        Assert.Throws<ArgumentException>(() => BlobKeyHelper.NormalizeKey("../etc/passwd"));
        Assert.Throws<ArgumentException>(() => BlobKeyHelper.NormalizeKey("alice/../bob/1.blob"));
        Assert.Throws<ArgumentException>(() => BlobKeyHelper.NormalizeKey(""));
    }

    [Fact]
    public async Task LocalBlobStorageService_StageCommitCopyReadDelete_CleansUpEmptyDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "foldersyncer_blob_unit_" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = Options.Create(new StorageOptions { Provider = "Local", RootPath = root });
            var store = new LocalBlobStorageService(options, NullLogger<LocalBlobStorageService>.Instance);

            // Stage and abort should clean up temp file
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("aborted payload")))
            {
                var stagedAbort = await store.StageUploadAsync("alice", ms, 1024);
                Assert.False(string.IsNullOrWhiteSpace(stagedAbort.TempHandle));
                await store.AbortTempUploadAsync(stagedAbort.TempHandle);
                Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "alice", ".tmp")));
            }

            // Stage and commit
            var payload = Encoding.UTF8.GetBytes("hello abstracted storage");
            TempUploadResult staged;
            using (var ms = new MemoryStream(payload))
            {
                staged = await store.StageUploadAsync("alice", ms, 1024);
            }

            var key = await store.CommitBlobAsync("alice", "abcdef12", 1, staged.TempHandle);
            Assert.Equal("alice/ab/abcdef12/1.blob", key);

            // Read back
            await using (var read = await store.OpenReadAsync(key))
            {
                Assert.NotNull(read);
                Assert.True(read!.SupportsRangeProcessing);
                Assert.Equal(payload.Length, read.ContentLength);
                using var copy = new MemoryStream();
                await read.Content.CopyToAsync(copy);
                Assert.Equal(payload, copy.ToArray());
            }

            // Copy to v2
            var copyKey = await store.CopyBlobAsync("alice", "abcdef12", 2, key);
            Assert.Equal("alice/ab/abcdef12/2.blob", copyKey);

            // Delete both versions and verify empty <fileId> directory is removed
            await store.DeleteBlobAsync(key);
            await store.DeleteBlobAsync(copyKey!);

            var fileDir = Path.Combine(root, "alice", "ab", "abcdef12");
            Assert.False(Directory.Exists(fileDir));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void AddBlobStorage_ThrowsForUnsupportedProvider()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Provider"] = "UnknownCloud"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBlobStorage(config);

        using var sp = services.BuildServiceProvider();
        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IBlobStorageService>());
        Assert.Contains("UnknownCloud", ex.Message);
    }

    [Fact]
    public async Task ServerWorksEndToEnd_WithNonFilesystemInMemoryBlobStore()
    {
        var inMemoryStore = new InMemoryObjectBlobStorageService();
        using var factory = new InMemoryBlobServerFixture(inMemoryStore);
        var client = factory.CreateClient();

        // Authenticate
        var loginResp = await client.PostAsJsonAsync(
            ApiRoutes.Login,
            new LoginRequest("memadmin", "Admin12345!", "dev-mem-1", "Memory Test Device"));
        loginResp.EnsureSuccessStatusCode();
        var login = await loginResp.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

        // 1. Upload a file
        var content = Encoding.UTF8.GetBytes("stored purely in memory like S3");
        var uploadReq = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path=docs/cloud.txt")
        {
            Content = new ByteArrayContent(content)
        };
        uploadReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var uploadResp = await client.SendAsync(uploadReq);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var fileDto = await uploadResp.Content.ReadFromJsonAsync<FileDto>();
        Assert.NotNull(fileDto);
        Assert.Equal(1, inMemoryStore.BlobCount);

        // 2. Hash mismatch triggers AbortTempUploadAsync (no leaked temp uploads)
        var badHashReq = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path=docs/bad.txt")
        {
            Content = new ByteArrayContent(content)
        };
        badHashReq.Headers.Add(ApiHeaders.ContentSha256, "0000000000000000000000000000000000000000000000000000000000000000");
        var badHashResp = await client.SendAsync(badHashReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badHashResp.StatusCode);
        Assert.Equal(0, inMemoryStore.PendingTempCount);

        // 3. Download works with a non-seekable stream (SupportsRangeProcessing = false)
        var downloadResp = await client.GetAsync($"api/files/{fileDto!.Id}/content");
        downloadResp.EnsureSuccessStatusCode();
        var downloadedBytes = await downloadResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(content, downloadedBytes);

        // 4. Storage info falls back to DB-tracked usage when backend reports null space info
        var storageResp = await client.GetAsync(ApiRoutes.Storage);
        storageResp.EnsureSuccessStatusCode();
        var storageInfo = await storageResp.Content.ReadFromJsonAsync<StorageInfoDto>();
        Assert.NotNull(storageInfo);
        Assert.Equal(content.Length, storageInfo!.UsedSpace);

        // 5. Soft delete, restore (uses CopyBlobAsync), and purge (uses DeleteBlobAsync)
        var deleteResp = await client.DeleteAsync($"api/files/{fileDto.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var restoreResp = await client.PostAsJsonAsync($"api/trash/{fileDto.Id}/restore", new RestoreRequest(null));
        restoreResp.EnsureSuccessStatusCode();
        Assert.Equal(2, inMemoryStore.BlobCount); // v1 + restored copy v3

        var deleteAgainResp = await client.DeleteAsync($"api/files/{fileDto.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteAgainResp.StatusCode);

        var purgeResp = await client.DeleteAsync($"api/trash/{fileDto.Id}");
        purgeResp.EnsureSuccessStatusCode();
        Assert.Equal(0, inMemoryStore.BlobCount);
    }

    private sealed class InMemoryBlobServerFixture : WebApplicationFactory<Program>
    {
        private readonly IBlobStorageService _blobStore;
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "foldersyncer_mem_srv_" + Guid.NewGuid().ToString("N"));
        private string DbPath => Path.Combine(_tempDir, "test.db");

        public InMemoryBlobServerFixture(IBlobStorageService blobStore)
        {
            _blobStore = blobStore;
            Directory.CreateDirectory(_tempDir);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={DbPath}",
                    ["Bootstrap:AdminUsername"] = "memadmin",
                    ["Bootstrap:AdminPassword"] = "Admin12345!"
                });
            });

            builder.ConfigureServices(services =>
            {
                var dbOptions = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<ServerDbContext>));
                if (dbOptions != null) services.Remove(dbOptions);
                services.AddDbContext<ServerDbContext>(o => o.UseSqlite($"Data Source={DbPath}"));

                var blobDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IBlobStorageService));
                if (blobDescriptor != null) services.Remove(blobDescriptor);
                services.AddSingleton(_blobStore);
            });

            builder.UseEnvironment("Testing");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// Simulates an S3-style object store: opaque temp handles, non-seekable read streams, no DriveInfo.
    /// </summary>
    private sealed class InMemoryObjectBlobStorageService : IBlobStorageService
    {
        private readonly ConcurrentDictionary<string, byte[]> _temp = new();
        private readonly ConcurrentDictionary<string, byte[]> _blobs = new();

        public string ProviderName => "InMemory";
        public int BlobCount => _blobs.Count;
        public int PendingTempCount => _temp.Count;

        public string GetBlobKey(string username, string fileId, long version)
            => BlobKeyHelper.BuildBlobKey(username, fileId, version);

        public async Task<TempUploadResult> StageUploadAsync(
            string username, Stream inputStream, long maxSizeBytes, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await inputStream.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            if (bytes.LongLength > maxSizeBytes)
            {
                throw new InvalidOperationException($"Upload exceeded maximum allowed size of {maxSizeBytes} bytes.");
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var handle = "tmp:" + Guid.NewGuid().ToString("N");
            _temp[handle] = bytes;
            return new TempUploadResult(handle, bytes.LongLength, hash);
        }

        public Task AbortTempUploadAsync(string tempHandle, CancellationToken cancellationToken = default)
        {
            _temp.TryRemove(tempHandle, out _);
            return Task.CompletedTask;
        }

        public Task<string> CommitBlobAsync(
            string username, string fileId, long version, string tempHandle, CancellationToken cancellationToken = default)
        {
            if (!_temp.TryRemove(tempHandle, out var bytes))
            {
                throw new FileNotFoundException($"Temp upload handle not found: {tempHandle}");
            }

            var key = GetBlobKey(username, fileId, version);
            _blobs[key] = bytes;
            return Task.FromResult(key);
        }

        public Task<string?> CopyBlobAsync(
            string username, string fileId, long version, string sourceBlobKey, CancellationToken cancellationToken = default)
        {
            var normalized = BlobKeyHelper.NormalizeKey(sourceBlobKey);
            if (!_blobs.TryGetValue(normalized, out var bytes))
            {
                return Task.FromResult<string?>(null);
            }

            var targetKey = GetBlobKey(username, fileId, version);
            _blobs[targetKey] = bytes.ToArray();
            return Task.FromResult<string?>(targetKey);
        }

        public Task<BlobReadResult?> OpenReadAsync(string blobKey, CancellationToken cancellationToken = default)
        {
            var normalized = BlobKeyHelper.NormalizeKey(blobKey);
            if (!_blobs.TryGetValue(normalized, out var bytes))
            {
                return Task.FromResult<BlobReadResult?>(null);
            }

            // Wrap in a non-seekable stream to prove ASP.NET Core / endpoints don't assume FileStream
            Stream stream = new NonSeekableStream(new MemoryStream(bytes, writable: false));
            return Task.FromResult<BlobReadResult?>(
                new BlobReadResult(stream, bytes.LongLength, supportsRangeProcessing: false));
        }

        public Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default)
        {
            _blobs.TryRemove(BlobKeyHelper.NormalizeKey(blobKey), out _);
            return Task.CompletedTask;
        }

        public Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<StorageSpaceInfo?>(null);

        public Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        private sealed class NonSeekableStream(Stream inner) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => inner.ReadAsync(buffer, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
