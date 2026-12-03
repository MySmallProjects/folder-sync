using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using SMBLibrary;
using SMBLibrary.Client;

namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Abstraction over an authenticated SMB2 tree connection to a single share, enabling clean
/// per-operation lifecycle management and deterministic unit/integration testing.
/// </summary>
internal interface ISmbShareConnection : IDisposable
{
    ISMBFileStore FileStore { get; }
    int MaxReadSize { get; }
    int MaxWriteSize { get; }
}

/// <summary>
/// Pure .NET SMB2/CIFS implementation of <see cref="IBlobStorageService"/> powered by SMBLibrary.
/// Connects directly to an SMB share over TCP (default port 445) without requiring OS-level mounts.
/// In-flight uploads are staged locally via <see cref="LocalTempUploadStager"/> while computing
/// SHA-256 and verifying optimistic concurrency, then written atomically to the SMB share on commit.
/// </summary>
public sealed class SmbBlobStorageService : IBlobStorageService
{
    private const int DefaultChunkSize = 65536; // 64 KiB

    private readonly Func<ISmbShareConnection> _connectionFactory;
    private readonly string? _basePath;
    private readonly LocalTempUploadStager _stager;
    private readonly ILogger<SmbBlobStorageService> _logger;

    public string ProviderName => "Smb";

    public SmbBlobStorageService(IOptions<StorageOptions> options, ILogger<SmbBlobStorageService> logger)
        : this(CreateConnectionFactory(options.Value.Smb), options.Value, logger)
    {
    }

    internal SmbBlobStorageService(
        Func<ISmbShareConnection> connectionFactory,
        StorageOptions options,
        ILogger<SmbBlobStorageService> logger)
    {
        _connectionFactory = connectionFactory;
        _basePath = NormalizeBasePath(options.Smb.BasePath);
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
        var smbTargetPath = ToSmbPath(blobKey);
        var smbTempPath = $"{smbTargetPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await Task.Run(() =>
            {
                using var conn = _connectionFactory();
                EnsureParentDirectories(conn.FileStore, smbTargetPath);

                try
                {
                    using (var localStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
                    {
                        WriteStreamToSmb(conn, smbTempPath, localStream, cancellationToken);
                    }

                    RenameFileOnSmb(conn.FileStore, smbTempPath, smbTargetPath);
                }
                catch
                {
                    TryDeleteFileOnSmb(conn.FileStore, smbTempPath);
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
        var sourceSmbPath = ToSmbPath(sourceBlobKey);
        var targetBlobKey = GetBlobKey(username, fileId, version);
        var targetSmbPath = ToSmbPath(targetBlobKey);
        var tempTargetSmbPath = $"{targetSmbPath}.{Guid.NewGuid():N}.copying";

        var copied = await Task.Run(() =>
        {
            using var conn = _connectionFactory();
            var status = conn.FileStore.CreateFile(
                out var srcHandle,
                out _,
                sourceSmbPath,
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                SMBLibrary.FileAttributes.Normal,
                ShareAccess.Read,
                CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                null);

            if (IsNotFoundStatus(status))
            {
                return false;
            }

            EnsureSuccess(status, $"open source SMB file '{sourceSmbPath}'");

            try
            {
                EnsureParentDirectories(conn.FileStore, targetSmbPath);

                var createDstStatus = conn.FileStore.CreateFile(
                    out var dstHandle,
                    out _,
                    tempTargetSmbPath,
                    AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE,
                    SMBLibrary.FileAttributes.Normal,
                    ShareAccess.None,
                    CreateDisposition.FILE_OVERWRITE_IF,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);
                EnsureSuccess(createDstStatus, $"create temp SMB copy '{tempTargetSmbPath}'");

                try
                {
                    long offset = 0;
                    var readChunkSize = Math.Clamp(conn.MaxReadSize, 4096, DefaultChunkSize);

                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var readStatus = conn.FileStore.ReadFile(out var data, srcHandle, offset, readChunkSize);
                        if (readStatus == NTStatus.STATUS_END_OF_FILE || data == null || data.Length == 0)
                        {
                            break;
                        }

                        EnsureSuccess(readStatus, $"read SMB file '{sourceSmbPath}'");
                        WriteBufferChunks(conn, dstHandle, offset, data, cancellationToken);
                        offset += data.Length;
                    }
                }
                finally
                {
                    conn.FileStore.CloseFile(dstHandle);
                }

                RenameFileOnSmb(conn.FileStore, tempTargetSmbPath, targetSmbPath);
                return true;
            }
            catch
            {
                TryDeleteFileOnSmb(conn.FileStore, tempTargetSmbPath);
                throw;
            }
            finally
            {
                conn.FileStore.CloseFile(srcHandle);
            }
        }, cancellationToken);

        return copied ? targetBlobKey : null;
    }

    public Task<BlobReadResult?> OpenReadAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var smbPath = ToSmbPath(blobKey);

        return Task.Run<BlobReadResult?>(() =>
        {
            var conn = _connectionFactory();
            try
            {
                var status = conn.FileStore.CreateFile(
                    out var fileHandle,
                    out _,
                    smbPath,
                    AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                    SMBLibrary.FileAttributes.Normal,
                    ShareAccess.Read,
                    CreateDisposition.FILE_OPEN,
                    CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                    null);

                if (IsNotFoundStatus(status))
                {
                    conn.Dispose();
                    return null;
                }

                EnsureSuccess(status, $"open SMB file '{smbPath}'");

                long length = 0;
                var infoStatus = conn.FileStore.GetFileInformation(
                    out var fileInfo,
                    fileHandle,
                    FileInformationClass.FileStandardInformation);
                if (infoStatus == NTStatus.STATUS_SUCCESS && fileInfo is FileStandardInformation stdInfo)
                {
                    length = stdInfo.EndOfFile;
                }

                var stream = new SmbReadStream(conn, fileHandle, length);
                return new BlobReadResult(stream, length, supportsRangeProcessing: true);
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }, cancellationToken);
    }

    public Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var smbPath = ToSmbPath(blobKey);

        return Task.Run(() =>
        {
            try
            {
                using var conn = _connectionFactory();
                TryDeleteFileOnSmb(conn.FileStore, smbPath);

                // Best-effort cleanup of empty <fileId> parent directory
                var lastSep = smbPath.LastIndexOf('\\');
                if (lastSep > 0)
                {
                    var parentDir = smbPath[..lastSep];
                    TryDeleteEmptyDirectoryOnSmb(conn.FileStore, parentDir);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete SMB blob '{Path}'", smbPath);
            }
        }, cancellationToken);
    }

    public Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<StorageSpaceInfo?>(() =>
        {
            try
            {
                using var conn = _connectionFactory();
                var status = conn.FileStore.GetFileSystemInformation(
                    out var fsInfo,
                    FileSystemInformationClass.FileFsFullSizeInformation);

                if (status == NTStatus.STATUS_SUCCESS && fsInfo is FileFsFullSizeInformation fullSize)
                {
                    var bytesPerUnit = (long)fullSize.SectorsPerAllocationUnit * fullSize.BytesPerSector;
                    var total = fullSize.TotalAllocationUnits * bytesPerUnit;
                    var free = fullSize.CallerAvailableAllocationUnits * bytesPerUnit;
                    return new StorageSpaceInfo(total, Math.Max(0, total - free));
                }

                status = conn.FileStore.GetFileSystemInformation(
                    out fsInfo,
                    FileSystemInformationClass.FileFsSizeInformation);

                if (status == NTStatus.STATUS_SUCCESS && fsInfo is FileFsSizeInformation sizeInfo)
                {
                    var bytesPerUnit = (long)sizeInfo.SectorsPerAllocationUnit * sizeInfo.BytesPerSector;
                    var total = sizeInfo.TotalAllocationUnits * bytesPerUnit;
                    var free = sizeInfo.AvailableAllocationUnits * bytesPerUnit;
                    return new StorageSpaceInfo(total, Math.Max(0, total - free));
                }

                return null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not query SMB share space info");
                return null;
            }
        }, cancellationToken);
    }

    public Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default)
        => _stager.CleanupAsync(TimeSpan.FromHours(1), cancellationToken);

    internal string ToSmbPath(string blobKey)
    {
        var normalized = BlobKeyHelper.NormalizeKey(blobKey);
        var combined = string.IsNullOrEmpty(_basePath) ? normalized : $"{_basePath}/{normalized}";
        return combined.Replace('/', '\\');
    }

    private static string? NormalizeBasePath(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return null;
        }

        return BlobKeyHelper.NormalizeKey(basePath);
    }

    private static void EnsureParentDirectories(ISMBFileStore fileStore, string smbFilePath)
    {
        var lastSep = smbFilePath.LastIndexOf('\\');
        if (lastSep <= 0)
        {
            return;
        }

        var parentPath = smbFilePath[..lastSep];
        var segments = parentPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;

        foreach (var segment in segments)
        {
            current = string.IsNullOrEmpty(current) ? segment : $"{current}\\{segment}";
            var status = fileStore.CreateFile(
                out var dirHandle,
                out _,
                current,
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                SMBLibrary.FileAttributes.Directory,
                ShareAccess.Read | ShareAccess.Write,
                CreateDisposition.FILE_OPEN_IF,
                CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
                null);

            if (status == NTStatus.STATUS_SUCCESS)
            {
                fileStore.CloseFile(dirHandle);
            }
            else if (status != NTStatus.STATUS_OBJECT_NAME_COLLISION)
            {
                EnsureSuccess(status, $"ensure SMB directory '{current}'");
            }
        }
    }

    private static void WriteStreamToSmb(
        ISmbShareConnection conn,
        string smbFilePath,
        Stream source,
        CancellationToken cancellationToken)
    {
        var status = conn.FileStore.CreateFile(
            out var handle,
            out _,
            smbFilePath,
            AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Normal,
            ShareAccess.None,
            CreateDisposition.FILE_OVERWRITE_IF,
            CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
            null);
        EnsureSuccess(status, $"create SMB file '{smbFilePath}'");

        try
        {
            var chunkSize = Math.Clamp(conn.MaxWriteSize, 4096, DefaultChunkSize);
            var buffer = new byte[chunkSize];
            long offset = 0;
            int bytesRead;

            while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = bytesRead == buffer.Length ? buffer : buffer[..bytesRead];
                WriteBufferChunks(conn, handle, offset, data, cancellationToken);
                offset += bytesRead;
            }
        }
        finally
        {
            conn.FileStore.CloseFile(handle);
        }
    }

    private static void WriteBufferChunks(
        ISmbShareConnection conn,
        object fileHandle,
        long startOffset,
        byte[] data,
        CancellationToken cancellationToken)
    {
        var maxWrite = Math.Clamp(conn.MaxWriteSize, 4096, DefaultChunkSize);
        var writtenTotal = 0;

        while (writtenTotal < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(maxWrite, data.Length - writtenTotal);
            byte[] slice;
            if (writtenTotal == 0 && count == data.Length)
            {
                slice = data;
            }
            else
            {
                slice = new byte[count];
                Buffer.BlockCopy(data, writtenTotal, slice, 0, count);
            }

            var status = conn.FileStore.WriteFile(out var bytesWritten, fileHandle, startOffset + writtenTotal, slice);
            EnsureSuccess(status, "write SMB file chunk");
            if (bytesWritten <= 0)
            {
                throw new IOException("SMB server accepted 0 bytes during WriteFile.");
            }
            writtenTotal += bytesWritten;
        }
    }

    private static void RenameFileOnSmb(ISMBFileStore fileStore, string sourcePath, string targetPath)
    {
        var status = fileStore.CreateFile(
            out var handle,
            out _,
            sourcePath,
            AccessMask.DELETE | AccessMask.GENERIC_WRITE | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Normal,
            ShareAccess.None,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
            null);
        EnsureSuccess(status, $"open SMB temp file '{sourcePath}' for rename");

        try
        {
            var renameInfo = new FileRenameInformationType2
            {
                ReplaceIfExists = true,
                FileName = targetPath
            };

            var renameStatus = fileStore.SetFileInformation(handle, renameInfo);
            if (renameStatus != NTStatus.STATUS_SUCCESS)
            {
                // Some SMB servers reject ReplaceIfExists=true when target exists; delete target and retry once
                TryDeleteFileOnSmb(fileStore, targetPath);
                renameStatus = fileStore.SetFileInformation(handle, renameInfo);
                EnsureSuccess(renameStatus, $"rename SMB file '{sourcePath}' -> '{targetPath}'");
            }
        }
        finally
        {
            fileStore.CloseFile(handle);
        }
    }

    private static void TryDeleteFileOnSmb(ISMBFileStore fileStore, string smbPath)
    {
        var status = fileStore.CreateFile(
            out var handle,
            out _,
            smbPath,
            AccessMask.DELETE | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Normal,
            ShareAccess.Delete,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
            null);

        if (status != NTStatus.STATUS_SUCCESS)
        {
            return;
        }

        try
        {
            fileStore.SetFileInformation(handle, new FileDispositionInformation { DeletePending = true });
        }
        finally
        {
            fileStore.CloseFile(handle);
        }
    }

    private static void TryDeleteEmptyDirectoryOnSmb(ISMBFileStore fileStore, string smbDirPath)
    {
        var status = fileStore.CreateFile(
            out var handle,
            out _,
            smbDirPath,
            AccessMask.DELETE | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Directory,
            ShareAccess.Delete | ShareAccess.Read | ShareAccess.Write,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
            null);

        if (status != NTStatus.STATUS_SUCCESS)
        {
            return;
        }

        try
        {
            // SMB servers automatically fail this with STATUS_DIRECTORY_NOT_EMPTY if files remain
            fileStore.SetFileInformation(handle, new FileDispositionInformation { DeletePending = true });
        }
        finally
        {
            fileStore.CloseFile(handle);
        }
    }

    private static bool IsNotFoundStatus(NTStatus status)
        => status is NTStatus.STATUS_OBJECT_NAME_NOT_FOUND
            or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND
            or NTStatus.STATUS_NO_SUCH_FILE;

    private static void EnsureSuccess(NTStatus status, string operation)
    {
        if (status != NTStatus.STATUS_SUCCESS)
        {
            throw new IOException($"SMB operation '{operation}' failed with NTStatus: {status}.");
        }
    }

    private static Func<ISmbShareConnection> CreateConnectionFactory(SmbStorageOptions smb)
    {
        if (string.IsNullOrWhiteSpace(smb.Host))
        {
            throw new InvalidOperationException("Storage:Smb:Host must be configured when Storage:Provider is 'Smb'.");
        }

        if (string.IsNullOrWhiteSpace(smb.ShareName))
        {
            throw new InvalidOperationException("Storage:Smb:ShareName must be configured when Storage:Provider is 'Smb'.");
        }

        var host = smb.Host.Trim();
        var port = smb.Port > 0 ? smb.Port : 445;
        var shareName = smb.ShareName.Trim();
        var domain = smb.Domain ?? string.Empty;
        var username = smb.Username ?? string.Empty;
        var password = smb.Password ?? string.Empty;

        return () => Smb2ShareConnection.Connect(host, port, shareName, domain, username, password);
    }

    private sealed class Smb2ShareConnection : ISmbShareConnection
    {
        private readonly SMB2Client _client;
        private bool _disposed;

        public ISMBFileStore FileStore { get; }
        public int MaxReadSize => (int)Math.Min(_client.MaxReadSize, int.MaxValue);
        public int MaxWriteSize => (int)Math.Min(_client.MaxWriteSize, int.MaxValue);

        private Smb2ShareConnection(SMB2Client client, ISMBFileStore fileStore)
        {
            _client = client;
            FileStore = fileStore;
        }

        public static Smb2ShareConnection Connect(
            string host,
            int port,
            string shareName,
            string domain,
            string username,
            string password)
        {
            var client = new SMB2Client();
            var address = ResolveHostAddress(host);
            var connected = client.Connect(address, SMBTransportType.DirectTCPTransport);
            if (!connected)
            {
                throw new IOException($"Failed to connect to SMB server '{host}:{port}'.");
            }

            try
            {
                var loginStatus = client.Login(domain, username, password);
                if (loginStatus != NTStatus.STATUS_SUCCESS)
                {
                    throw new IOException($"SMB login failed for '{host}' (user '{username}'): {loginStatus}.");
                }

                var fileStore = client.TreeConnect(shareName, out var treeStatus);
                if (fileStore == null || treeStatus != NTStatus.STATUS_SUCCESS)
                {
                    throw new IOException($"SMB TreeConnect to share '\\\\{host}\\{shareName}' failed: {treeStatus}.");
                }

                return new Smb2ShareConnection(client, fileStore);
            }
            catch
            {
                try { client.Logoff(); } catch { }
                try { client.Disconnect(); } catch { }
                throw;
            }
        }

        private static IPAddress ResolveHostAddress(string host)
        {
            if (IPAddress.TryParse(host, out var ip))
            {
                return ip;
            }

            var addresses = Dns.GetHostAddresses(host);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault()
                ?? throw new IOException($"Could not resolve SMB host '{host}'.");
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            try { FileStore.Disconnect(); } catch { }
            try { _client.Logoff(); } catch { }
            try { _client.Disconnect(); } catch { }
        }
    }

    /// <summary>
    /// Seekable, streaming read-only <see cref="Stream"/> backed by an open SMB2 file handle.
    /// Disposing the stream closes the SMB handle and tears down the scoped share connection.
    /// </summary>
    private sealed class SmbReadStream : Stream
    {
        private readonly ISmbShareConnection _connection;
        private readonly object _fileHandle;
        private readonly long _length;
        private readonly int _chunkSize;
        private long _position;
        private bool _disposed;

        public SmbReadStream(ISmbShareConnection connection, object fileHandle, long length)
        {
            _connection = connection;
            _fileHandle = fileHandle;
            _length = length;
            _chunkSize = Math.Clamp(connection.MaxReadSize, 4096, DefaultChunkSize);
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (count <= 0 || _position >= _length)
            {
                return 0;
            }

            var toRead = (int)Math.Min(Math.Min(count, _chunkSize), _length - _position);
            var status = _connection.FileStore.ReadFile(out var data, _fileHandle, _position, toRead);
            if (status == NTStatus.STATUS_END_OF_FILE || data == null || data.Length == 0)
            {
                return 0;
            }

            EnsureSuccess(status, "read SMB file stream");
            var bytesToCopy = Math.Min(data.Length, count);
            Buffer.BlockCopy(data, 0, buffer, offset, bytesToCopy);
            _position += bytesToCopy;
            return bytesToCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() => Read(buffer, offset, count), cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(Task.Run(() =>
            {
                var temp = new byte[Math.Min(buffer.Length, _chunkSize)];
                var read = Read(temp, 0, temp.Length);
                if (read > 0)
                {
                    temp.AsSpan(0, read).CopyTo(buffer.Span);
                }
                return read;
            }, cancellationToken));
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            ArgumentOutOfRangeException.ThrowIfNegative(target);
            _position = target;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    try { _connection.FileStore.CloseFile(_fileHandle); } catch { }
                    _connection.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
