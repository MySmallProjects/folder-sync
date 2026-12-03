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
using SMBLibrary;
using SMBLibrary.Client;

namespace FolderSyncEr.Server.IntegrationTests;

public class SmbBlobStorageServiceTests
{
    [Fact]
    public void ToSmbPath_FormatsBackslashesWithOptionalBasePath()
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "foldersyncer_smb_path_" + Guid.NewGuid().ToString("N"));
        try
        {
            var fakeStore = new FakeSmbFileStore();
            var withBase = new SmbBlobStorageService(
                () => new FakeSmbShareConnection(fakeStore),
                new StorageOptions
                {
                    Provider = "Smb",
                    TempPath = stagingRoot,
                    Smb = new SmbStorageOptions { Host = "nas", ShareName = "sync", BasePath = "/FolderSyncEr/blobs/" }
                },
                NullLogger<SmbBlobStorageService>.Instance);

            Assert.Equal(@"FolderSyncEr\blobs\alice\ab\abcdef12\1.blob", withBase.ToSmbPath("alice/ab/abcdef12/1.blob"));

            var noBase = new SmbBlobStorageService(
                () => new FakeSmbShareConnection(fakeStore),
                new StorageOptions
                {
                    Provider = "Smb",
                    TempPath = stagingRoot,
                    Smb = new SmbStorageOptions { Host = "nas", ShareName = "sync", BasePath = "" }
                },
                NullLogger<SmbBlobStorageService>.Instance);

            Assert.Equal(@"alice\ab\abcdef12\1.blob", noBase.ToSmbPath("alice/ab/abcdef12/1.blob"));
        }
        finally
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
    }

    [Fact]
    public void Constructor_ThrowsWhenHostOrShareNameMissing()
    {
        var missingHost = Options.Create(new StorageOptions
        {
            Provider = "Smb",
            Smb = new SmbStorageOptions { Host = "", ShareName = "sync" }
        });
        Assert.Throws<InvalidOperationException>(() =>
            new SmbBlobStorageService(missingHost, NullLogger<SmbBlobStorageService>.Instance));

        var missingShare = Options.Create(new StorageOptions
        {
            Provider = "Smb",
            Smb = new SmbStorageOptions { Host = "192.168.1.50", ShareName = "" }
        });
        Assert.Throws<InvalidOperationException>(() =>
            new SmbBlobStorageService(missingShare, NullLogger<SmbBlobStorageService>.Instance));
    }

    [Fact]
    public async Task SmbBlobStorageService_StageCommitReadSeekCopyDeleteAndSpaceInfo()
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "foldersyncer_smb_unit_" + Guid.NewGuid().ToString("N"));
        try
        {
            var fakeStore = new FakeSmbFileStore(totalBytes: 500_000_000_000, freeBytes: 300_000_000_000);
            var smb = new SmbBlobStorageService(
                () => new FakeSmbShareConnection(fakeStore, maxReadSize: 16384, maxWriteSize: 16384),
                new StorageOptions
                {
                    Provider = "Smb",
                    TempPath = stagingRoot,
                    Smb = new SmbStorageOptions { Host = "nas.local", ShareName = "sync", BasePath = "blobs" }
                },
                NullLogger<SmbBlobStorageService>.Instance);

            Assert.Equal("Smb", smb.ProviderName);

            // 1. Stage & Abort cleans up local temp without touching SMB
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("aborted")))
            {
                var aborted = await smb.StageUploadAsync("alice", ms, 1024 * 1024);
                await smb.AbortTempUploadAsync(aborted.TempHandle);
                Assert.Empty(fakeStore.FilePaths);
                Assert.Empty(Directory.EnumerateFiles(Path.Combine(stagingRoot, "alice", ".tmp")));
            }

            // 2. Stage & Commit a multi-chunk payload (> 64 KiB)
            var payload = new byte[150_000];
            RandomNumberGenerator.Fill(payload);
            TempUploadResult staged;
            using (var ms = new MemoryStream(payload))
            {
                staged = await smb.StageUploadAsync("alice", ms, 1024 * 1024);
            }

            var key = await smb.CommitBlobAsync("alice", "ab123456", 1, staged.TempHandle);
            Assert.Equal("alice/ab/ab123456/1.blob", key);
            Assert.Contains(@"blobs\alice\ab\ab123456\1.blob", fakeStore.FilePaths);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(stagingRoot, "alice", ".tmp")));

            // 3. OpenReadAsync streams full payload and supports Seek
            await using (var read = await smb.OpenReadAsync(key))
            {
                Assert.NotNull(read);
                Assert.True(read!.SupportsRangeProcessing);
                Assert.Equal(payload.Length, read.ContentLength);

                // Seek to middle and read 32 bytes
                read.Content.Seek(50_000, SeekOrigin.Begin);
                var slice = new byte[32];
                var n = await read.Content.ReadAsync(slice);
                Assert.Equal(32, n);
                Assert.Equal(payload[50_000..50_032], slice);

                // Rewind and read full content
                read.Content.Seek(0, SeekOrigin.Begin);
                using var full = new MemoryStream();
                await read.Content.CopyToAsync(full);
                Assert.Equal(payload, full.ToArray());
            }

            // 4. CopyBlobAsync copies to v2; missing source returns null
            var v2Key = await smb.CopyBlobAsync("alice", "ab123456", 2, key);
            Assert.Equal("alice/ab/ab123456/2.blob", v2Key);
            Assert.Null(await smb.CopyBlobAsync("alice", "ab123456", 3, "alice/ab/ab123456/99.blob"));

            await using (var v2Read = await smb.OpenReadAsync(v2Key!))
            {
                Assert.NotNull(v2Read);
                using var copy = new MemoryStream();
                await v2Read!.Content.CopyToAsync(copy);
                Assert.Equal(payload, copy.ToArray());
            }

            // 5. Space info from FileFsFullSizeInformation
            var space = await smb.GetSpaceInfoAsync();
            Assert.NotNull(space);
            Assert.Equal(500_000_000_000 / 4096 * 4096, space!.TotalBytes);
            Assert.True(space.UsedBytes > 0);

            // 6. Delete v1 (dir still has v2 -> kept), then delete v2 (empty <fileId> dir removed)
            await smb.DeleteBlobAsync(key);
            Assert.True(fakeStore.DirectoryExists(@"blobs\alice\ab\ab123456"));

            await smb.DeleteBlobAsync(v2Key!);
            Assert.False(fakeStore.DirectoryExists(@"blobs\alice\ab\ab123456"));
            Assert.Null(await smb.OpenReadAsync(key));
        }
        finally
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ServerEndToEnd_WithSmbBlobStorageService_SupportsUploadRangeDownloadTrashAndPurge()
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "foldersyncer_smb_e2e_stage_" + Guid.NewGuid().ToString("N"));
        var fakeStore = new FakeSmbFileStore(totalBytes: 100_000_000_000, freeBytes: 60_000_000_000);
        var smbService = new SmbBlobStorageService(
            () => new FakeSmbShareConnection(fakeStore),
            new StorageOptions
            {
                Provider = "Smb",
                TempPath = stagingRoot,
                Smb = new SmbStorageOptions { Host = "nas.test", ShareName = "sync", BasePath = "server-blobs" }
            },
            NullLogger<SmbBlobStorageService>.Instance);

        try
        {
            using var factory = new CustomBlobServerFixture(smbService);
            var client = factory.CreateClient();

            var loginResp = await client.PostAsJsonAsync(
                ApiRoutes.Login,
                new LoginRequest("smbadmin", "Admin12345!", "dev-smb-1", "SMB Test Device"));
            loginResp.EnsureSuccessStatusCode();
            var login = await loginResp.Content.ReadFromJsonAsync<LoginResponse>();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

            // 1. Upload with SHA-256 verification
            var payload = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-stored-on-smb");
            var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            var uploadReq = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path=reports/q4.txt")
            {
                Content = new ByteArrayContent(payload)
            };
            uploadReq.Headers.Add(ApiHeaders.ContentSha256, sha256);
            var uploadResp = await client.SendAsync(uploadReq);
            Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
            var fileDto = await uploadResp.Content.ReadFromJsonAsync<FileDto>();
            Assert.NotNull(fileDto);
            Assert.Single(fakeStore.FilePaths);

            // 2. Full download
            var dlResp = await client.GetAsync($"api/files/{fileDto!.Id}/content");
            dlResp.EnsureSuccessStatusCode();
            Assert.Equal(payload, await dlResp.Content.ReadAsByteArrayAsync());

            // 3. HTTP Range download (206 Partial Content) works over SMB seekable stream
            var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"api/files/{fileDto.Id}/content");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 9);
            var rangeResp = await client.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            Assert.Equal("0123456789", await rangeResp.Content.ReadAsStringAsync());

            // 4. Storage space info reports SMB share capacity
            var storageResp = await client.GetAsync(ApiRoutes.Storage);
            storageResp.EnsureSuccessStatusCode();
            var storageDto = await storageResp.Content.ReadFromJsonAsync<StorageInfoDto>();
            Assert.NotNull(storageDto);
            Assert.True(storageDto!.TotalSpace > 0);
            Assert.True(storageDto.UsedSpace > 0);

            // 5. Soft delete, restore (CopyBlobAsync on SMB), then purge (DeleteBlobAsync on SMB)
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/files/{fileDto.Id}")).StatusCode);

            var restoreResp = await client.PostAsJsonAsync($"api/trash/{fileDto.Id}/restore", new RestoreRequest(null));
            restoreResp.EnsureSuccessStatusCode();
            Assert.Equal(2, fakeStore.FilePaths.Count);

            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/files/{fileDto.Id}")).StatusCode);
            var purgeResp = await client.DeleteAsync($"api/trash/{fileDto.Id}");
            purgeResp.EnsureSuccessStatusCode();
            Assert.Empty(fakeStore.FilePaths);
        }
        finally
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
    }

    private sealed class CustomBlobServerFixture : WebApplicationFactory<Program>
    {
        private readonly IBlobStorageService _blobStore;
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "foldersyncer_smb_srv_" + Guid.NewGuid().ToString("N"));
        private string DbPath => Path.Combine(_tempDir, "test.db");

        public CustomBlobServerFixture(IBlobStorageService blobStore)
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
                    ["Bootstrap:AdminUsername"] = "smbadmin",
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

    private sealed class FakeSmbShareConnection(ISMBFileStore store, int maxReadSize = 65536, int maxWriteSize = 65536) : ISmbShareConnection
    {
        public ISMBFileStore FileStore => store;
        public int MaxReadSize => maxReadSize;
        public int MaxWriteSize => maxWriteSize;
        public void Dispose() { }
    }

    /// <summary>
    /// In-memory <see cref="ISMBFileStore"/> faithfully enforcing SMB2 path, directory, rename,
    /// delete-on-close, and space-query semantics for deterministic tests.
    /// </summary>
    private sealed class FakeSmbFileStore : ISMBFileStore
    {
        private readonly object _lock = new();
        private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly long _totalBytes;
        private readonly long _freeBytes;

        private sealed class HandleState
        {
            public string Path { get; set; } = string.Empty;
            public bool IsDirectory { get; set; }
            public bool DeleteOnClose { get; set; }
        }

        public FakeSmbFileStore(long totalBytes = 100_000_000_000, long freeBytes = 80_000_000_000)
        {
            _totalBytes = totalBytes;
            _freeBytes = freeBytes;
        }

        public IReadOnlyCollection<string> FilePaths
        {
            get { lock (_lock) return _files.Keys.ToList(); }
        }

        public bool DirectoryExists(string path)
        {
            lock (_lock) return _dirs.Contains(Normalize(path));
        }

        public uint MaxReadSize => 65536;
        public uint MaxWriteSize => 65536;

        public NTStatus CreateFile(
            out object handle,
            out FileStatus fileStatus,
            string path,
            AccessMask desiredAccess,
            SMBLibrary.FileAttributes fileAttributes,
            ShareAccess shareAccess,
            CreateDisposition createDisposition,
            CreateOptions createOptions,
            SecurityContext securityContext)
        {
            handle = null!;
            fileStatus = FileStatus.FILE_DOES_NOT_EXIST;
            var norm = Normalize(path);
            var isDir = (createOptions & CreateOptions.FILE_DIRECTORY_FILE) != 0;

            lock (_lock)
            {
                if (isDir)
                {
                    if (_dirs.Contains(norm))
                    {
                        if (createDisposition == CreateDisposition.FILE_CREATE)
                        {
                            return NTStatus.STATUS_OBJECT_NAME_COLLISION;
                        }
                        handle = new HandleState { Path = norm, IsDirectory = true };
                        fileStatus = FileStatus.FILE_OPENED;
                        return NTStatus.STATUS_SUCCESS;
                    }

                    if (createDisposition == CreateDisposition.FILE_OPEN)
                    {
                        return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                    }

                    if (!ParentExists(norm))
                    {
                        return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
                    }

                    _dirs.Add(norm);
                    handle = new HandleState { Path = norm, IsDirectory = true };
                    fileStatus = FileStatus.FILE_CREATED;
                    return NTStatus.STATUS_SUCCESS;
                }

                // File handling
                var exists = _files.ContainsKey(norm);
                if (!exists)
                {
                    if (createDisposition == CreateDisposition.FILE_OPEN)
                    {
                        return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                    }

                    if (!ParentExists(norm))
                    {
                        return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
                    }

                    _files[norm] = Array.Empty<byte>();
                    handle = new HandleState { Path = norm, IsDirectory = false };
                    fileStatus = FileStatus.FILE_CREATED;
                    return NTStatus.STATUS_SUCCESS;
                }

                if (createDisposition == CreateDisposition.FILE_OVERWRITE_IF || createDisposition == CreateDisposition.FILE_OVERWRITE)
                {
                    _files[norm] = Array.Empty<byte>();
                }

                handle = new HandleState { Path = norm, IsDirectory = false };
                fileStatus = FileStatus.FILE_OPENED;
                return NTStatus.STATUS_SUCCESS;
            }
        }

        public NTStatus CloseFile(object handle)
        {
            if (handle is not HandleState state) return NTStatus.STATUS_INVALID_HANDLE;
            lock (_lock)
            {
                if (state.DeleteOnClose)
                {
                    if (state.IsDirectory)
                    {
                        var prefix = state.Path + "\\";
                        var hasChildren = _files.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            || _dirs.Any(d => d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                        if (!hasChildren)
                        {
                            _dirs.Remove(state.Path);
                        }
                    }
                    else
                    {
                        _files.Remove(state.Path);
                    }
                }
            }
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
        {
            data = null!;
            if (handle is not HandleState state || state.IsDirectory) return NTStatus.STATUS_INVALID_HANDLE;

            lock (_lock)
            {
                if (!_files.TryGetValue(state.Path, out var bytes))
                {
                    return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                }

                if (offset >= bytes.Length)
                {
                    return NTStatus.STATUS_END_OF_FILE;
                }

                var count = (int)Math.Min(maxCount, bytes.Length - offset);
                data = new byte[count];
                Buffer.BlockCopy(bytes, (int)offset, data, 0, count);
                return NTStatus.STATUS_SUCCESS;
            }
        }

        public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
        {
            numberOfBytesWritten = 0;
            if (handle is not HandleState state || state.IsDirectory) return NTStatus.STATUS_INVALID_HANDLE;

            lock (_lock)
            {
                if (!_files.TryGetValue(state.Path, out var existing))
                {
                    return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                }

                var needed = (int)(offset + data.Length);
                if (needed > existing.Length)
                {
                    Array.Resize(ref existing, needed);
                }

                Buffer.BlockCopy(data, 0, existing, (int)offset, data.Length);
                _files[state.Path] = existing;
                numberOfBytesWritten = data.Length;
                return NTStatus.STATUS_SUCCESS;
            }
        }

        public NTStatus GetFileInformation(out FileInformation result, object handle, FileInformationClass informationClass)
        {
            result = null!;
            if (handle is not HandleState state) return NTStatus.STATUS_INVALID_HANDLE;

            lock (_lock)
            {
                if (informationClass == FileInformationClass.FileStandardInformation && _files.TryGetValue(state.Path, out var bytes))
                {
                    result = new FileStandardInformation
                    {
                        EndOfFile = bytes.Length,
                        AllocationSize = bytes.Length,
                        Directory = false
                    };
                    return NTStatus.STATUS_SUCCESS;
                }
            }
            return NTStatus.STATUS_NOT_SUPPORTED;
        }

        public NTStatus SetFileInformation(object handle, FileInformation information)
        {
            if (handle is not HandleState state) return NTStatus.STATUS_INVALID_HANDLE;

            lock (_lock)
            {
                if (information is FileDispositionInformation disp)
                {
                    if (disp.DeletePending && state.IsDirectory)
                    {
                        var prefix = state.Path + "\\";
                        var hasChildren = _files.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            || _dirs.Any(d => d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                        if (hasChildren)
                        {
                            return NTStatus.STATUS_DIRECTORY_NOT_EMPTY;
                        }
                    }

                    state.DeleteOnClose = disp.DeletePending;
                    return NTStatus.STATUS_SUCCESS;
                }

                if (information is FileRenameInformationType2 rename)
                {
                    var target = Normalize(rename.FileName);
                    if (!_files.TryGetValue(state.Path, out var bytes))
                    {
                        return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                    }

                    if (_files.ContainsKey(target) && !rename.ReplaceIfExists)
                    {
                        return NTStatus.STATUS_OBJECT_NAME_COLLISION;
                    }

                    _files.Remove(state.Path);
                    _files[target] = bytes;
                    state.Path = target;
                    return NTStatus.STATUS_SUCCESS;
                }
            }
            return NTStatus.STATUS_NOT_SUPPORTED;
        }

        public NTStatus GetFileSystemInformation(out FileSystemInformation result, FileSystemInformationClass informationClass)
        {
            if (informationClass == FileSystemInformationClass.FileFsFullSizeInformation)
            {
                const uint bytesPerSector = 512;
                const uint sectorsPerUnit = 8; // 4096 bytes per allocation unit
                const long bytesPerUnit = bytesPerSector * sectorsPerUnit;
                result = new FileFsFullSizeInformation
                {
                    BytesPerSector = bytesPerSector,
                    SectorsPerAllocationUnit = sectorsPerUnit,
                    TotalAllocationUnits = _totalBytes / bytesPerUnit,
                    CallerAvailableAllocationUnits = _freeBytes / bytesPerUnit,
                    ActualAvailableAllocationUnits = _freeBytes / bytesPerUnit
                };
                return NTStatus.STATUS_SUCCESS;
            }

            result = null!;
            return NTStatus.STATUS_NOT_SUPPORTED;
        }

        public NTStatus Disconnect() => NTStatus.STATUS_SUCCESS;
        public NTStatus FlushFileBuffers(object handle) => NTStatus.STATUS_SUCCESS;
        public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus UnlockFile(object handle, long byteOffset, long length) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass) { result = []; return NTStatus.STATUS_NOT_SUPPORTED; }
        public NTStatus SetFileSystemInformation(FileSystemInformation information) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation) { result = null!; return NTStatus.STATUS_NOT_SUPPORTED; }
        public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) { ioRequest = null!; return NTStatus.STATUS_NOT_SUPPORTED; }
        public NTStatus Cancel(object ioRequest) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength) { output = Array.Empty<byte>(); return NTStatus.STATUS_NOT_SUPPORTED; }

        private bool ParentExists(string normalizedPath)
        {
            var idx = normalizedPath.LastIndexOf('\\');
            if (idx <= 0) return true;
            return _dirs.Contains(normalizedPath[..idx]);
        }

        private static string Normalize(string p) => p.Trim('\\');
    }
}
