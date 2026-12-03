using System.Text;
using FolderSyncEr.Server.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.IntegrationTests;

public class SftpAndFtpBlobStorageServiceTests
{
    [Fact]
    public void Sftp_Constructor_ValidatesRequiredOptions()
    {
        Assert.Throws<InvalidOperationException>(() => new SftpBlobStorageService(
            Options.Create(new StorageOptions { Provider = "Sftp", Sftp = new SftpStorageOptions { Host = "", Username = "u", Password = "p" } }),
            NullLogger<SftpBlobStorageService>.Instance));

        Assert.Throws<InvalidOperationException>(() => new SftpBlobStorageService(
            Options.Create(new StorageOptions { Provider = "Sftp", Sftp = new SftpStorageOptions { Host = "h", Username = "", Password = "p" } }),
            NullLogger<SftpBlobStorageService>.Instance));

        Assert.Throws<InvalidOperationException>(() => new SftpBlobStorageService(
            Options.Create(new StorageOptions { Provider = "Sftp", Sftp = new SftpStorageOptions { Host = "h", Username = "u", Password = "", PrivateKeyPath = "" } }),
            NullLogger<SftpBlobStorageService>.Instance));
    }

    [Fact]
    public async Task SftpBlobStorageService_StageCommitReadCopyDelete_WorksEndToEnd()
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "foldersyncer_sftp_unit_" + Guid.NewGuid().ToString("N"));
        try
        {
            var fakeFs = new FakeRemoteFs();
            var options = new StorageOptions
            {
                Provider = "Sftp",
                TempPath = stagingRoot,
                Sftp = new SftpStorageOptions { Host = "sftp.local", Username = "svc", Password = "pw", BasePath = "/srv/blobs" }
            };

            var sftp = new SftpBlobStorageService(
                () => new FakeSftpSession(fakeFs),
                options,
                NullLogger<SftpBlobStorageService>.Instance);

            Assert.Equal("Sftp", sftp.ProviderName);
            Assert.Equal("/srv/blobs/alice/ab/ab123456/1.blob", sftp.ToRemotePath("alice/ab/ab123456/1.blob"));

            // Stage & Abort
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("abort me")))
            {
                var aborted = await sftp.StageUploadAsync("alice", ms, 1024 * 1024);
                await sftp.AbortTempUploadAsync(aborted.TempHandle);
                Assert.Empty(fakeFs.Files);
            }

            // Stage & Commit
            var payload = Encoding.UTF8.GetBytes("hello SFTP blob storage!");
            TempUploadResult staged;
            using (var ms = new MemoryStream(payload))
            {
                staged = await sftp.StageUploadAsync("alice", ms, 1024 * 1024);
            }

            var key = await sftp.CommitBlobAsync("alice", "ab123456", 1, staged.TempHandle);
            Assert.Equal("alice/ab/ab123456/1.blob", key);
            Assert.True(fakeFs.Files.ContainsKey("/srv/blobs/alice/ab/ab123456/1.blob"));

            // OpenRead (seekable stream)
            await using (var read = await sftp.OpenReadAsync(key))
            {
                Assert.NotNull(read);
                Assert.True(read!.SupportsRangeProcessing);
                Assert.Equal(payload.Length, read.ContentLength);
                using var copy = new MemoryStream();
                await read.Content.CopyToAsync(copy);
                Assert.Equal(payload, copy.ToArray());
            }

            // Copy to v2 + missing source returns null
            var v2Key = await sftp.CopyBlobAsync("alice", "ab123456", 2, key);
            Assert.Equal("alice/ab/ab123456/2.blob", v2Key);
            Assert.Null(await sftp.CopyBlobAsync("alice", "ab123456", 3, "alice/ab/ab123456/99.blob"));

            // Space info is null
            Assert.Null(await sftp.GetSpaceInfoAsync());

            // Delete both versions and verify empty <fileId> directory cleanup
            await sftp.DeleteBlobAsync(key);
            Assert.Contains("/srv/blobs/alice/ab/ab123456", fakeFs.Directories);
            await sftp.DeleteBlobAsync(v2Key!);
            Assert.DoesNotContain("/srv/blobs/alice/ab/ab123456", fakeFs.Directories);
            Assert.Null(await sftp.OpenReadAsync(key));
        }
        finally
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
    }

    [Fact]
    public void Ftp_Constructor_ValidatesHost()
    {
        Assert.Throws<InvalidOperationException>(() => new FtpBlobStorageService(
            Options.Create(new StorageOptions { Provider = "Ftp", Ftp = new FtpStorageOptions { Host = "" } }),
            NullLogger<FtpBlobStorageService>.Instance));
    }

    [Fact]
    public async Task FtpBlobStorageService_StageCommitReadCopyDelete_WorksEndToEnd()
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "foldersyncer_ftp_unit_" + Guid.NewGuid().ToString("N"));
        try
        {
            var fakeFs = new FakeRemoteFs();
            var options = new StorageOptions
            {
                Provider = "Ftp",
                TempPath = stagingRoot,
                Ftp = new FtpStorageOptions { Host = "ftp.local", BasePath = "/foldersyncer/blobs" }
            };

            var ftp = new FtpBlobStorageService(
                _ => Task.FromResult<IFtpSession>(new FakeFtpSession(fakeFs)),
                options,
                NullLogger<FtpBlobStorageService>.Instance);

            Assert.Equal("Ftp", ftp.ProviderName);
            Assert.Equal("/foldersyncer/blobs/alice/cd/cd987654/1.blob", ftp.ToRemotePath("alice/cd/cd987654/1.blob"));

            // Stage & Abort
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("abort me")))
            {
                var aborted = await ftp.StageUploadAsync("alice", ms, 1024 * 1024);
                await ftp.AbortTempUploadAsync(aborted.TempHandle);
                Assert.Empty(fakeFs.Files);
            }

            // Stage & Commit
            var payload = Encoding.UTF8.GetBytes("hello FTP/FTPS blob storage!");
            TempUploadResult staged;
            using (var ms = new MemoryStream(payload))
            {
                staged = await ftp.StageUploadAsync("alice", ms, 1024 * 1024);
            }

            var key = await ftp.CommitBlobAsync("alice", "cd987654", 1, staged.TempHandle);
            Assert.Equal("alice/cd/cd987654/1.blob", key);
            Assert.True(fakeFs.Files.ContainsKey("/foldersyncer/blobs/alice/cd/cd987654/1.blob"));

            // OpenRead (non-seekable stream)
            await using (var read = await ftp.OpenReadAsync(key))
            {
                Assert.NotNull(read);
                Assert.False(read!.SupportsRangeProcessing);
                Assert.Equal(payload.Length, read.ContentLength);
                using var copy = new MemoryStream();
                await read.Content.CopyToAsync(copy);
                Assert.Equal(payload, copy.ToArray());
            }

            // Copy to v2 + missing source returns null
            var v2Key = await ftp.CopyBlobAsync("alice", "cd987654", 2, key);
            Assert.Equal("alice/cd/cd987654/2.blob", v2Key);
            Assert.Null(await ftp.CopyBlobAsync("alice", "cd987654", 3, "alice/cd/cd987654/99.blob"));

            // Space info is null
            Assert.Null(await ftp.GetSpaceInfoAsync());

            // Delete both versions and verify empty <fileId> directory cleanup
            await ftp.DeleteBlobAsync(key);
            Assert.Contains("/foldersyncer/blobs/alice/cd/cd987654", fakeFs.Directories);
            await ftp.DeleteBlobAsync(v2Key!);
            Assert.DoesNotContain("/foldersyncer/blobs/alice/cd/cd987654", fakeFs.Directories);
            Assert.Null(await ftp.OpenReadAsync(key));
        }
        finally
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
    }

    private sealed class FakeRemoteFs
    {
        public object SyncRoot { get; } = new();
        public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public void EnsureDirectories(string dirPath)
        {
            lock (SyncRoot)
            {
                var isAbs = dirPath.StartsWith('/');
                var segments = dirPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var current = isAbs ? "" : null;
                foreach (var seg in segments)
                {
                    current = current == null ? seg : current.Length == 0 ? "/" + seg : current + "/" + seg;
                    Directories.Add(current);
                }
            }
        }

        public bool TryDeleteEmptyDirectory(string dirPath)
        {
            lock (SyncRoot)
            {
                if (!Directories.Contains(dirPath)) return false;
                var prefix = dirPath + "/";
                if (Files.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)) ||
                    Directories.Any(d => d.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    return false;
                }
                Directories.Remove(dirPath);
                return true;
            }
        }
    }

    private sealed class FakeSftpSession(FakeRemoteFs fs) : ISftpSession
    {
        public bool Exists(string remotePath)
        {
            lock (fs.SyncRoot) return fs.Files.ContainsKey(remotePath) || fs.Directories.Contains(remotePath);
        }

        public void CreateDirectory(string remotePath)
        {
            lock (fs.SyncRoot) fs.Directories.Add(remotePath);
        }

        public void UploadFile(Stream input, string remotePath)
        {
            using var ms = new MemoryStream();
            input.CopyTo(ms);
            lock (fs.SyncRoot) fs.Files[remotePath] = ms.ToArray();
        }

        public void RenameFile(string oldPath, string newPath)
        {
            lock (fs.SyncRoot)
            {
                if (!fs.Files.Remove(oldPath, out var bytes))
                    throw new FileNotFoundException(oldPath);
                fs.Files[newPath] = bytes;
            }
        }

        public Stream OpenRead(string remotePath, out long length)
        {
            lock (fs.SyncRoot)
            {
                if (!fs.Files.TryGetValue(remotePath, out var bytes))
                    throw new FileNotFoundException(remotePath);
                length = bytes.Length;
                return new MemoryStream(bytes, writable: false);
            }
        }

        public void DeleteFile(string remotePath)
        {
            lock (fs.SyncRoot) fs.Files.Remove(remotePath);
        }

        public bool TryDeleteEmptyDirectory(string remoteDirPath) => fs.TryDeleteEmptyDirectory(remoteDirPath);
        public void Dispose() { }
    }

    private sealed class FakeFtpSession(FakeRemoteFs fs) : IFtpSession
    {
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        {
            lock (fs.SyncRoot) return Task.FromResult(fs.Files.ContainsKey(remotePath));
        }

        public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
        {
            lock (fs.SyncRoot) return Task.FromResult(fs.Files.TryGetValue(remotePath, out var b) ? b.LongLength : -1L);
        }

        public Task EnsureDirectoryAsync(string remoteDirPath, CancellationToken ct)
        {
            fs.EnsureDirectories(remoteDirPath);
            return Task.CompletedTask;
        }

        public async Task UploadStreamAsync(Stream input, string remotePath, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await input.CopyToAsync(ms, ct);
            lock (fs.SyncRoot) fs.Files[remotePath] = ms.ToArray();
        }

        public Task RenameAsync(string oldPath, string newPath, CancellationToken ct)
        {
            lock (fs.SyncRoot)
            {
                if (!fs.Files.Remove(oldPath, out var bytes))
                    throw new FileNotFoundException(oldPath);
                fs.Files[newPath] = bytes;
            }
            return Task.CompletedTask;
        }

        public Task<Stream> OpenReadAsync(string remotePath, CancellationToken ct)
        {
            lock (fs.SyncRoot)
            {
                if (!fs.Files.TryGetValue(remotePath, out var bytes))
                    throw new FileNotFoundException(remotePath);
                return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
            }
        }

        public Task CompleteReadAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteFileAsync(string remotePath, CancellationToken ct)
        {
            lock (fs.SyncRoot) fs.Files.Remove(remotePath);
            return Task.CompletedTask;
        }

        public Task<bool> TryDeleteEmptyDirectoryAsync(string remoteDirPath, CancellationToken ct)
            => Task.FromResult(fs.TryDeleteEmptyDirectory(remoteDirPath));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
