using System.Security.Cryptography;

namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Local scratch staging helper shared by storage backends. Streams incoming uploads to disk while
/// enforcing max upload size and computing SHA-256, so rejected or conflicting uploads never hit
/// remote storage (S3 / SMB).
/// </summary>
internal sealed class LocalTempUploadStager
{
    private readonly string _stagingRoot;
    private readonly ILogger _logger;

    public LocalTempUploadStager(string stagingRoot, ILogger logger)
    {
        _stagingRoot = Path.GetFullPath(stagingRoot);
        _logger = logger;
        Directory.CreateDirectory(_stagingRoot);
    }

    public static string ResolveDefaultStagingRoot(StorageOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.TempPath))
        {
            return Path.GetFullPath(options.TempPath);
        }

        return Path.Combine(Path.GetTempPath(), "foldersyncer-staging");
    }

    public async Task<TempUploadResult> StageAsync(
        string username,
        Stream inputStream,
        long maxSizeBytes,
        CancellationToken cancellationToken)
    {
        var userFolder = BlobKeyHelper.SanitizeUserSegment(username);
        var tempHandle = $"{userFolder}/.tmp/{Guid.NewGuid():N}.tmp";
        var tempFilePath = ResolveStagedFilePath(tempHandle);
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
            return new TempUploadResult(tempHandle, totalBytes, computedSha256);
        }
        catch
        {
            TryDeleteFile(tempFilePath);
            throw;
        }
    }

    public string ResolveStagedFilePath(string tempHandle)
    {
        var normalized = BlobKeyHelper.NormalizeKey(tempHandle);
        var relativeOsPath = normalized.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_stagingRoot, relativeOsPath));

        var rootWithSep = _stagingRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _stagingRoot
            : _stagingRoot + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Staged temp handle escapes staging root: '{tempHandle}'.", nameof(tempHandle));
        }

        return fullPath;
    }

    public Task AbortAsync(string tempHandle)
    {
        if (string.IsNullOrWhiteSpace(tempHandle))
        {
            return Task.CompletedTask;
        }

        try
        {
            var path = ResolveStagedFilePath(tempHandle);
            TryDeleteFile(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to abort staged temp upload {TempHandle}", tempHandle);
        }

        return Task.CompletedTask;
    }

    public Task CleanupAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(_stagingRoot))
            {
                return Task.CompletedTask;
            }

            foreach (var userDir in Directory.EnumerateDirectories(_stagingRoot))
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
                        if (DateTime.UtcNow - fileInfo.CreationTimeUtc > maxAge)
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
            _logger.LogWarning(ex, "Failed to sweep leftover staged temp files");
        }

        return Task.CompletedTask;
    }

    internal static void TryDeleteFile(string path)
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
