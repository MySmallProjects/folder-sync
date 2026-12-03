using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Abstraction over a connected SFTP session, enabling scoped per-operation lifecycle management
/// and deterministic unit/integration testing.
/// </summary>
internal interface ISftpSession : IDisposable
{
    bool Exists(string remotePath);
    void CreateDirectory(string remotePath);
    void UploadFile(Stream input, string remotePath);
    void RenameFile(string oldPath, string newPath);
    Stream OpenRead(string remotePath, out long length);
    void DeleteFile(string remotePath);
    bool TryDeleteEmptyDirectory(string remoteDirPath);
}

/// <summary>
/// SFTP implementation of <see cref="IBlobStorageService"/> powered by SSH.NET.
/// Supports password and/or SSH private key authentication, optional host key fingerprint pinning,
/// atomic temp-upload + rename commits, and seekable streaming downloads.
/// </summary>
public sealed class SftpBlobStorageService : IBlobStorageService
{
    private readonly Func<ISftpSession> _sessionFactory;
    private readonly string? _basePath;
    private readonly bool _basePathIsAbsolute;
    private readonly LocalTempUploadStager _stager;
    private readonly ILogger<SftpBlobStorageService> _logger;

    public string ProviderName => "Sftp";

    public SftpBlobStorageService(IOptions<StorageOptions> options, ILogger<SftpBlobStorageService> logger)
        : this(CreateSessionFactory(options.Value.Sftp), options.Value, logger)
    {
    }

    internal SftpBlobStorageService(
        Func<ISftpSession> sessionFactory,
        StorageOptions options,
        ILogger<SftpBlobStorageService> logger)
    {
        _sessionFactory = sessionFactory;
        var rawBase = options.Sftp.BasePath?.Trim();
        _basePathIsAbsolute = !string.IsNullOrEmpty(rawBase) && rawBase.StartsWith('/');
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
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var session = _sessionFactory();
                EnsureParentDirectories(session, remoteTargetPath);

                try
                {
                    using (var localStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
                    {
                        session.UploadFile(localStream, remoteTempPath);
                    }

                    ReplaceViaRename(session, remoteTempPath, remoteTargetPath);
                }
                catch
                {
                    TryDeleteRemoteFile(session, remoteTempPath);
                    throw;
                }
            }, cancellationToken);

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
        var sourceRemotePath = ToRemotePath(sourceBlobKey);
        var targetBlobKey = GetBlobKey(username, fileId, version);
        var targetRemotePath = ToRemotePath(targetBlobKey);
        var remoteTempPath = $"{targetRemotePath}.{Guid.NewGuid():N}.copying";

        var copied = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var session = _sessionFactory();
            if (!session.Exists(sourceRemotePath))
            {
                return false;
            }

            EnsureParentDirectories(session, targetRemotePath);

            try
            {
                using (var srcStream = session.OpenRead(sourceRemotePath, out _))
                {
                    session.UploadFile(srcStream, remoteTempPath);
                }

                ReplaceViaRename(session, remoteTempPath, targetRemotePath);
                return true;
            }
            catch
            {
                TryDeleteRemoteFile(session, remoteTempPath);
                throw;
            }
        }, cancellationToken);

        return copied ? targetBlobKey : null;
    }

    public Task<BlobReadResult?> OpenReadAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var remotePath = ToRemotePath(blobKey);

        return Task.Run<BlobReadResult?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = _sessionFactory();
            try
            {
                if (!session.Exists(remotePath))
                {
                    session.Dispose();
                    return null;
                }

                var inner = session.OpenRead(remotePath, out var length);
                var wrapped = new SessionOwnedStream(inner, session);
                return new BlobReadResult(wrapped, length >= 0 ? length : null, supportsRangeProcessing: inner.CanSeek);
            }
            catch (SftpPathNotFoundException)
            {
                session.Dispose();
                return null;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }, cancellationToken);
    }

    public Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var remotePath = ToRemotePath(blobKey);

        return Task.Run(() =>
        {
            try
            {
                using var session = _sessionFactory();
                TryDeleteRemoteFile(session, remotePath);

                var lastSlash = remotePath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    session.TryDeleteEmptyDirectory(remotePath[..lastSlash]);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete SFTP blob '{Path}'", remotePath);
            }
        }, cancellationToken);
    }

    public Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<StorageSpaceInfo?>(null);

    public Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default)
        => _stager.CleanupAsync(TimeSpan.FromHours(1), cancellationToken);

    internal string ToRemotePath(string blobKey)
    {
        var normalized = BlobKeyHelper.NormalizeKey(blobKey);
        var combined = string.IsNullOrEmpty(_basePath) ? normalized : $"{_basePath}/{normalized}";
        return _basePathIsAbsolute ? "/" + combined : combined;
    }

    private static void EnsureParentDirectories(ISftpSession session, string remoteFilePath)
    {
        var lastSlash = remoteFilePath.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            return;
        }

        var parentDir = remoteFilePath[..lastSlash];
        var isAbsolute = parentDir.StartsWith('/');
        var segments = parentDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = isAbsolute ? string.Empty : null;

        foreach (var segment in segments)
        {
            current = current == null
                ? segment
                : current.Length == 0
                    ? "/" + segment
                    : current + "/" + segment;

            if (!session.Exists(current))
            {
                try
                {
                    session.CreateDirectory(current);
                }
                catch
                {
                    // Guard against race when concurrent uploads create the same directory
                    if (!session.Exists(current))
                    {
                        throw;
                    }
                }
            }
        }
    }

    private static void ReplaceViaRename(ISftpSession session, string tempPath, string targetPath)
    {
        try
        {
            session.RenameFile(tempPath, targetPath);
        }
        catch
        {
            // SFTP v3 servers without posix-rename@openssh.com reject rename over an existing file
            TryDeleteRemoteFile(session, targetPath);
            session.RenameFile(tempPath, targetPath);
        }
    }

    private static void TryDeleteRemoteFile(ISftpSession session, string remotePath)
    {
        try
        {
            if (session.Exists(remotePath))
            {
                session.DeleteFile(remotePath);
            }
        }
        catch (SftpPathNotFoundException)
        {
            // Already deleted
        }
        catch
        {
            // Best effort
        }
    }

    private static Func<ISftpSession> CreateSessionFactory(SftpStorageOptions sftp)
    {
        if (string.IsNullOrWhiteSpace(sftp.Host))
        {
            throw new InvalidOperationException("Storage:Sftp:Host must be configured when Storage:Provider is 'Sftp'.");
        }

        if (string.IsNullOrWhiteSpace(sftp.Username))
        {
            throw new InvalidOperationException("Storage:Sftp:Username must be configured when Storage:Provider is 'Sftp'.");
        }

        if (string.IsNullOrWhiteSpace(sftp.Password) && string.IsNullOrWhiteSpace(sftp.PrivateKeyPath))
        {
            throw new InvalidOperationException("Either Storage:Sftp:Password or Storage:Sftp:PrivateKeyPath must be configured when Storage:Provider is 'Sftp'.");
        }

        var host = sftp.Host.Trim();
        var port = sftp.Port > 0 ? sftp.Port : 22;
        var username = sftp.Username.Trim();
        var password = sftp.Password;
        var keyPath = sftp.PrivateKeyPath;
        var keyPassphrase = sftp.PrivateKeyPassphrase;
        var expectedFingerprint = sftp.HostKeyFingerprint?.Trim();

        return () => SshNetSftpSession.Connect(host, port, username, password, keyPath, keyPassphrase, expectedFingerprint);
    }

    private sealed class SshNetSftpSession : ISftpSession
    {
        private readonly SftpClient _client;
        private readonly List<IDisposable> _authDisposables;
        private bool _disposed;

        private SshNetSftpSession(SftpClient client, List<IDisposable> authDisposables)
        {
            _client = client;
            _authDisposables = authDisposables;
        }

        public static SshNetSftpSession Connect(
            string host,
            int port,
            string username,
            string? password,
            string? keyPath,
            string? keyPassphrase,
            string? expectedFingerprint)
        {
            var methods = new List<AuthenticationMethod>();
            var disposables = new List<IDisposable>();

            try
            {
                if (!string.IsNullOrWhiteSpace(keyPath))
                {
                    var keyFile = string.IsNullOrEmpty(keyPassphrase)
                        ? new PrivateKeyFile(keyPath)
                        : new PrivateKeyFile(keyPath, keyPassphrase);
                    disposables.Add(keyFile);
                    var keyAuth = new PrivateKeyAuthenticationMethod(username, keyFile);
                    disposables.Add(keyAuth);
                    methods.Add(keyAuth);
                }

                if (!string.IsNullOrEmpty(password))
                {
                    var passAuth = new PasswordAuthenticationMethod(username, password);
                    disposables.Add(passAuth);
                    methods.Add(passAuth);
                }

                var connInfo = new Renci.SshNet.ConnectionInfo(host, port, username, methods.ToArray());
                var client = new SftpClient(connInfo);

                if (!string.IsNullOrEmpty(expectedFingerprint))
                {
                    client.HostKeyReceived += (_, e) =>
                    {
                        e.CanTrust = MatchesFingerprint(e.HostKey, expectedFingerprint);
                    };
                }

                client.Connect();
                return new SshNetSftpSession(client, disposables);
            }
            catch
            {
                foreach (var d in disposables)
                {
                    try { d.Dispose(); } catch { }
                }
                throw;
            }
        }

        private static bool MatchesFingerprint(byte[] hostKey, string expected)
        {
            var sha256Bytes = SHA256.HashData(hostKey);
            if (expected.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
            {
                var actualBase64 = Convert.ToBase64String(sha256Bytes).TrimEnd('=');
                var expectedBase64 = expected["SHA256:".Length..].Trim().TrimEnd('=');
                return string.Equals(actualBase64, expectedBase64, StringComparison.Ordinal);
            }

            var cleaned = expected.Replace(":", "").Replace("-", "").Trim();
            var actualSha256Hex = Convert.ToHexString(sha256Bytes);
            if (string.Equals(actualSha256Hex, cleaned, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var actualMd5Hex = Convert.ToHexString(MD5.HashData(hostKey));
            return string.Equals(actualMd5Hex, cleaned, StringComparison.OrdinalIgnoreCase);
        }

        public bool Exists(string remotePath) => _client.Exists(remotePath);
        public void CreateDirectory(string remotePath) => _client.CreateDirectory(remotePath);
        public void UploadFile(Stream input, string remotePath) => _client.UploadFile(input, remotePath, canOverride: true);
        public void RenameFile(string oldPath, string newPath) => _client.RenameFile(oldPath, newPath, isPosix: true);
        public void DeleteFile(string remotePath) => _client.DeleteFile(remotePath);

        public Stream OpenRead(string remotePath, out long length)
        {
            var stream = _client.OpenRead(remotePath);
            length = stream.CanSeek ? stream.Length : -1;
            return stream;
        }

        public bool TryDeleteEmptyDirectory(string remoteDirPath)
        {
            try
            {
                if (!_client.Exists(remoteDirPath))
                {
                    return false;
                }

                var hasEntries = _client.ListDirectory(remoteDirPath)
                    .Any(entry => entry.Name is not "." and not "..");
                if (hasEntries)
                {
                    return false;
                }

                _client.DeleteDirectory(remoteDirPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { if (_client.IsConnected) _client.Disconnect(); } catch { }
            try { _client.Dispose(); } catch { }
            foreach (var d in _authDisposables)
            {
                try { d.Dispose(); } catch { }
            }
        }
    }

    private sealed class SessionOwnedStream(Stream inner, ISftpSession session) : Stream
    {
        private bool _disposed;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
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
                    try { session.Dispose(); } catch { }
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
                try { session.Dispose(); } catch { }
            }
            await base.DisposeAsync();
        }
    }
}
