using System.Net;
using FluentFTP;
using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Abstraction over a connected async FTP/FTPS session, enabling scoped per-operation lifecycle
/// management and deterministic unit/integration testing.
/// </summary>
internal interface IFtpSession : IAsyncDisposable
{
    Task<bool> FileExistsAsync(string remotePath, CancellationToken ct);
    Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct);
    Task EnsureDirectoryAsync(string remoteDirPath, CancellationToken ct);
    Task UploadStreamAsync(Stream input, string remotePath, CancellationToken ct);
    Task RenameAsync(string oldPath, string newPath, CancellationToken ct);
    Task<Stream> OpenReadAsync(string remotePath, CancellationToken ct);
    Task CompleteReadAsync(CancellationToken ct);
    Task DeleteFileAsync(string remotePath, CancellationToken ct);
    Task<bool> TryDeleteEmptyDirectoryAsync(string remoteDirPath, CancellationToken ct);
}

/// <summary>
/// FTP/FTPS implementation of <see cref="IBlobStorageService"/> powered by FluentFTP.
/// Supports Auto/Explicit/Implicit FTPS, passive/active data connections, atomic temp-upload +
/// rename commits, and streaming downloads.
/// </summary>
public sealed class FtpBlobStorageService : IBlobStorageService
{
    private readonly Func<CancellationToken, Task<IFtpSession>> _sessionFactory;
    private readonly string? _basePath;
    private readonly LocalTempUploadStager _stager;
    private readonly ILogger<FtpBlobStorageService> _logger;

    public string ProviderName => "Ftp";

    public FtpBlobStorageService(IOptions<StorageOptions> options, ILogger<FtpBlobStorageService> logger)
        : this(CreateSessionFactory(options.Value.Ftp), options.Value, logger)
    {
    }

    internal FtpBlobStorageService(
        Func<CancellationToken, Task<IFtpSession>> sessionFactory,
        StorageOptions options,
        ILogger<FtpBlobStorageService> logger)
    {
        _sessionFactory = sessionFactory;
        var rawBase = options.Ftp.BasePath?.Trim();
        _basePath = string.IsNullOrWhiteSpace(rawBase) || rawBase == "/"
            ? null
            : BlobKeyHelper.NormalizeKey(rawBase);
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
        var remoteTargetPath = ToRemotePath(blobKey);
        var remoteTempPath = $"{remoteTargetPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using var session = await _sessionFactory(cancellationToken);
            var parentDir = GetParentDirectory(remoteTargetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                await session.EnsureDirectoryAsync(parentDir, cancellationToken);
            }

            try
            {
                await using (var localStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                {
                    await session.UploadStreamAsync(localStream, remoteTempPath, cancellationToken);
                }

                await ReplaceViaRenameAsync(session, remoteTempPath, remoteTargetPath, cancellationToken);
            }
            catch
            {
                await TryDeleteRemoteFileAsync(session, remoteTempPath, cancellationToken);
                throw;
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
        // FTP has no server-side copy command and many servers limit concurrent connections per user,
        // so download to local staging first, then upload + rename atomically.
        await using var readResult = await OpenReadAsync(sourceBlobKey, cancellationToken);
        if (readResult == null)
        {
            return null;
        }

        var staged = await _stager.StageAsync(username, readResult.Content, long.MaxValue, cancellationToken);
        try
        {
            return await CommitBlobAsync(username, fileId, version, staged.TempHandle, cancellationToken);
        }
        catch
        {
            await _stager.AbortAsync(staged.TempHandle);
            throw;
        }
    }

    public async Task<BlobReadResult?> OpenReadAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var remotePath = ToRemotePath(blobKey);
        var session = await _sessionFactory(cancellationToken);

        try
        {
            if (!await session.FileExistsAsync(remotePath, cancellationToken))
            {
                await session.DisposeAsync();
                return null;
            }

            var size = await session.GetFileSizeAsync(remotePath, cancellationToken);
            var inner = await session.OpenReadAsync(remotePath, cancellationToken);
            var wrapped = new FtpSessionOwnedStream(inner, session);
            return new BlobReadResult(wrapped, size >= 0 ? size : null, supportsRangeProcessing: false);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public async Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var remotePath = ToRemotePath(blobKey);
        try
        {
            await using var session = await _sessionFactory(cancellationToken);
            await TryDeleteRemoteFileAsync(session, remotePath, cancellationToken);

            var parentDir = GetParentDirectory(remotePath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                await session.TryDeleteEmptyDirectoryAsync(parentDir, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete FTP blob '{Path}'", remotePath);
        }
    }

    public Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<StorageSpaceInfo?>(null);

    public Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default)
        => _stager.CleanupAsync(TimeSpan.FromHours(1), cancellationToken);

    internal string ToRemotePath(string blobKey)
    {
        var normalized = BlobKeyHelper.NormalizeKey(blobKey);
        return string.IsNullOrEmpty(_basePath)
            ? "/" + normalized
            : "/" + _basePath + "/" + normalized;
    }

    private static string? GetParentDirectory(string remotePath)
    {
        var lastSlash = remotePath.LastIndexOf('/');
        return lastSlash > 0 ? remotePath[..lastSlash] : null;
    }

    private static async Task ReplaceViaRenameAsync(IFtpSession session, string tempPath, string targetPath, CancellationToken ct)
    {
        try
        {
            await session.RenameAsync(tempPath, targetPath, ct);
        }
        catch
        {
            await TryDeleteRemoteFileAsync(session, targetPath, ct);
            await session.RenameAsync(tempPath, targetPath, ct);
        }
    }

    private static async Task TryDeleteRemoteFileAsync(IFtpSession session, string remotePath, CancellationToken ct)
    {
        try
        {
            if (await session.FileExistsAsync(remotePath, ct))
            {
                await session.DeleteFileAsync(remotePath, ct);
            }
        }
        catch
        {
            // Best effort
        }
    }

    private static Func<CancellationToken, Task<IFtpSession>> CreateSessionFactory(FtpStorageOptions ftp)
    {
        if (string.IsNullOrWhiteSpace(ftp.Host))
        {
            throw new InvalidOperationException("Storage:Ftp:Host must be configured when Storage:Provider is 'Ftp'.");
        }

        var host = ftp.Host.Trim();
        var port = ftp.Port > 0 ? ftp.Port : 21;
        var username = string.IsNullOrWhiteSpace(ftp.Username) ? "anonymous" : ftp.Username.Trim();
        var password = ftp.Password ?? string.Empty;
        var encryptionMode = ParseEncryptionMode(ftp.EncryptionMode);
        var dataConnectionType = ParseDataConnectionType(ftp.DataConnectionType);
        var allowInvalidCerts = ftp.AllowInvalidCertificates;

        return ct => FluentFtpSession.ConnectAsync(
            host, port, username, password, encryptionMode, dataConnectionType, allowInvalidCerts, ct);
    }

    private static FtpEncryptionMode ParseEncryptionMode(string? mode) => (mode ?? "Auto").Trim().ToLowerInvariant() switch
    {
        "none" => FtpEncryptionMode.None,
        "explicit" => FtpEncryptionMode.Explicit,
        "implicit" => FtpEncryptionMode.Implicit,
        _ => FtpEncryptionMode.Auto
    };

    private static FtpDataConnectionType ParseDataConnectionType(string? type) => (type ?? "AutoPassive").Trim().ToLowerInvariant() switch
    {
        "pasv" => FtpDataConnectionType.PASV,
        "epsv" => FtpDataConnectionType.EPSV,
        "autoactive" => FtpDataConnectionType.AutoActive,
        _ => FtpDataConnectionType.AutoPassive
    };

    private sealed class FluentFtpSession : IFtpSession
    {
        private readonly AsyncFtpClient _client;
        private bool _disposed;

        private FluentFtpSession(AsyncFtpClient client)
        {
            _client = client;
        }

        public static async Task<IFtpSession> ConnectAsync(
            string host,
            int port,
            string username,
            string password,
            FtpEncryptionMode encryptionMode,
            FtpDataConnectionType dataConnectionType,
            bool allowInvalidCerts,
            CancellationToken ct)
        {
            var config = new FtpConfig
            {
                EncryptionMode = encryptionMode,
                DataConnectionType = dataConnectionType,
                ValidateAnyCertificate = allowInvalidCerts
            };

            var client = new AsyncFtpClient(host, new NetworkCredential(username, password), port, config);
            try
            {
                await client.Connect(ct);
                return new FluentFtpSession(client);
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }

        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
            => _client.FileExists(remotePath, ct);

        public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
            => _client.GetFileSize(remotePath, -1, ct);

        public Task EnsureDirectoryAsync(string remoteDirPath, CancellationToken ct)
            => _client.CreateDirectory(remoteDirPath, force: true, ct);

        public async Task UploadStreamAsync(Stream input, string remotePath, CancellationToken ct)
        {
            var status = await _client.UploadStream(input, remotePath, FtpRemoteExists.Overwrite, createRemoteDir: true, token: ct);
            if (status == FtpStatus.Failed)
            {
                throw new IOException($"FTP upload failed for '{remotePath}'.");
            }
        }

        public Task RenameAsync(string oldPath, string newPath, CancellationToken ct)
            => _client.Rename(oldPath, newPath, ct);

        public Task<Stream> OpenReadAsync(string remotePath, CancellationToken ct)
            => _client.OpenRead(remotePath, FtpDataType.Binary, 0, true, ct);

        public async Task CompleteReadAsync(CancellationToken ct)
        {
            try
            {
                await _client.GetReply(ct);
            }
            catch
            {
                // Best effort when closing a partially read FTP stream
            }
        }

        public Task DeleteFileAsync(string remotePath, CancellationToken ct)
            => _client.DeleteFile(remotePath, ct);

        public async Task<bool> TryDeleteEmptyDirectoryAsync(string remoteDirPath, CancellationToken ct)
        {
            try
            {
                if (!await _client.DirectoryExists(remoteDirPath, ct))
                {
                    return false;
                }

                var items = await _client.GetListing(remoteDirPath, ct);
                if (items.Length > 0)
                {
                    return false;
                }

                await _client.DeleteDirectory(remoteDirPath, ct);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            try { if (_client.IsConnected) await _client.Disconnect(); } catch { }
            await _client.DisposeAsync();
        }
    }

    private sealed class FtpSessionOwnedStream(Stream inner, IFtpSession session) : Stream
    {
        private bool _disposed;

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
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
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
                    try { inner.Dispose(); } catch { }
                    try { session.CompleteReadAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
                    try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                try { await inner.DisposeAsync(); } catch { }
                try { await session.CompleteReadAsync(CancellationToken.None); } catch { }
                try { await session.DisposeAsync(); } catch { }
            }
            await base.DisposeAsync();
        }
    }
}
