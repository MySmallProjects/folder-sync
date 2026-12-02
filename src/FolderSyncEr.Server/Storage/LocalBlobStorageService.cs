using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Local filesystem implementation of <see cref="IBlobStorageService"/>.
/// Stores versioned blobs under <c>{StorageRoot}/{user}/{fileId[..2]}/{fileId}/{version}.blob</c>
/// with atomic temp-file staging and automatic empty-directory cleanup.
/// </summary>
public sealed class LocalBlobStorageService : IBlobStorageService
{
    private readonly string _storageRoot;
    private readonly ILogger<LocalBlobStorageService> _logger;

    public string ProviderName => "Local";

    public LocalBlobStorageService(IOptions<StorageOptions> options, ILogger<LocalBlobStorageService> logger)
    {
        _logger = logger;
        var configuredRoot = options.Value.RootPath;
        _storageRoot = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(AppContext.BaseDirectory, "storage")
            : Path.GetFullPath(configuredRoot);

        Directory.CreateDirectory(_storageRoot);
    }

    public string GetBlobKey(string username, string fileId, long version)
        => BlobKeyHelper.BuildBlobKey(username, fileId, version);

    public async Task<TempUploadResult> StageUploadAsync(
        string username,
        Stream inputStream,
        long maxSizeBytes,
        CancellationToken cancellationToken = default)
    {
        var userFolder = BlobKeyHelper.SanitizeUserSegment(username);
        var tempKey = $"{userFolder}/.tmp/{Guid.NewGuid():N}.tmp";
        var tempFilePath = ResolveLocalPath(tempKey);
        Directory.CreateDirectory(Path.GetDirectoryName(tempFilePath)!);

        long totalBytes = 0;

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var fileStream = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int bytesRead;

                while ((bytesRead = await inputStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    totalBytes += bytesRead;
                    if (totalBytes > maxSizeBytes)
                    {
                        throw new InvalidOperationException($"Upload exceeded maximum allowed size of {maxSizeBytes} bytes.");
                    }

                    sha256.AppendData(buffer, 0, bytesRead);
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                }
            }

            var hashBytes = sha256.GetHashAndReset();
            var computedSha256 = Convert.ToHexString(hashBytes).ToLowerInvariant();

            return new TempUploadResult(tempKey, totalBytes, computedSha256);
        }
        catch
        {
            TryDeleteFile(tempFilePath);
            throw;
        }
    }

    public Task AbortTempUploadAsync(string tempHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tempHandle))
        {
            return Task.CompletedTask;
        }

        try
        {
            var tempFilePath = ResolveLocalPath(tempHandle);
            TryDeleteFile(tempFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to abort temp upload {TempHandle}", tempHandle);
        }

        return Task.CompletedTask;
    }

    public Task<string> CommitBlobAsync(
        string username,
        string fileId,
        long version,
        string tempHandle,
        CancellationToken cancellationToken = default)
    {
        var tempFilePath = ResolveLocalPath(tempHandle);
        var blobKey = GetBlobKey(username, fileId, version);
        var targetFilePath = ResolveLocalPath(blobKey);

        Directory.CreateDirectory(Path.GetDirectoryName(targetFilePath)!);
        File.Move(tempFilePath, targetFilePath, overwrite: true);

        return Task.FromResult(blobKey);
    }

    public async Task<string?> CopyBlobAsync(
        string username,
        string fileId,
        long version,
        string sourceBlobKey,
        CancellationToken cancellationToken = default)
    {
        var sourceFullPath = ResolveLocalPath(sourceBlobKey);
        if (!File.Exists(sourceFullPath))
        {
            return null;
        }

        var targetKey = GetBlobKey(username, fileId, version);
        var targetFullPath = ResolveLocalPath(targetKey);
        Directory.CreateDirectory(Path.GetDirectoryName(targetFullPath)!);

        // Copy via a temp name so a partially written blob is never served
        var tempTarget = targetFullPath + ".copying";
        try
        {
            await using (var src = new FileStream(sourceFullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var dst = new FileStream(tempTarget, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await src.CopyToAsync(dst, cancellationToken);
            }

            File.Move(tempTarget, targetFullPath, overwrite: true);
            return targetKey;
        }
        catch
        {
            TryDeleteFile(tempTarget);
            throw;
        }
    }

    public Task<BlobReadResult?> OpenReadAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveLocalPath(blobKey);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult<BlobReadResult?>(null);
        }

        var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<BlobReadResult?>(
            new BlobReadResult(stream, stream.Length, supportsRangeProcessing: true));
    }

    public Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveLocalPath(blobKey);
        if (File.Exists(fullPath))
        {
            try
            {
                File.Delete(fullPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete blob file at {Path}", fullPath);
                return Task.CompletedTask;
            }
        }

        // Clean up empty parent directory (the <fileId> folder) if no versions remain
        TryDeleteEmptyParentDirectory(Path.GetDirectoryName(fullPath));
        return Task.CompletedTask;
    }

    public Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var driveInfo = new DriveInfo(Path.GetPathRoot(_storageRoot) ?? "/");
            var total = driveInfo.TotalSize;
            var free = driveInfo.AvailableFreeSpace;
            return Task.FromResult<StorageSpaceInfo?>(new StorageSpaceInfo(total, Math.Max(0, total - free)));
        }
        catch
        {
            return Task.FromResult<StorageSpaceInfo?>(null);
        }
    }

    public Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Directory.Exists(_storageRoot))
            {
                return Task.CompletedTask;
            }

            foreach (var userDir in Directory.EnumerateDirectories(_storageRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var tmpDir = Path.Combine(userDir, ".tmp");
                if (!Directory.Exists(tmpDir))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(tmpDir, "*.tmp"))
                {
                    try
                    {
                        var fileInfo = new FileInfo(file);
                        if (DateTime.UtcNow - fileInfo.CreationTimeUtc > TimeSpan.FromHours(1))
                        {
                            fileInfo.Delete();
                        }
                    }
                    catch
                    {
                        // best effort
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sweep leftover temp files");
        }

        return Task.CompletedTask;
    }

    private string ResolveLocalPath(string blobKey)
    {
        var normalized = BlobKeyHelper.NormalizeKey(blobKey);
        var relativeOsPath = normalized.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_storageRoot, relativeOsPath));

        var rootWithSep = _storageRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _storageRoot
            : _storageRoot + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Resolved blob path escapes storage root: '{blobKey}'.", nameof(blobKey));
        }

        return fullPath;
    }

    private void TryDeleteEmptyParentDirectory(string? dirPath)
    {
        if (string.IsNullOrEmpty(dirPath))
        {
            return;
        }

        try
        {
            var fullDir = Path.GetFullPath(dirPath);
            if (string.Equals(fullDir, _storageRoot, StringComparison.Ordinal))
            {
                return;
            }

            if (Directory.Exists(fullDir) && !Directory.EnumerateFileSystemEntries(fullDir).Any())
            {
                Directory.Delete(fullDir);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not remove empty blob directory {DirPath}", dirPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best effort
        }
    }
}
