namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Result of staging an incoming upload stream before precondition checks and commit.
/// <see cref="TempHandle"/> is an opaque backend-specific identifier and must not be assumed
/// to be a local filesystem path.
/// </summary>
public record TempUploadResult(
    string TempHandle,
    long Size,
    string ComputedSha256
);

/// <summary>
/// Result of opening a blob for reading.
/// </summary>
public sealed class BlobReadResult : IAsyncDisposable, IDisposable
{
    public Stream Content { get; }
    public long? ContentLength { get; }
    public bool SupportsRangeProcessing { get; }

    public BlobReadResult(Stream content, long? contentLength = null, bool supportsRangeProcessing = false)
    {
        Content = content;
        ContentLength = contentLength;
        SupportsRangeProcessing = supportsRangeProcessing;
    }

    public void Dispose() => Content.Dispose();

    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>
/// Capacity snapshot reported by a storage backend, or null for unbounded backends (such as S3).
/// </summary>
public record StorageSpaceInfo(long TotalBytes, long UsedBytes);

/// <summary>
/// Backend-agnostic interface for storing, versioning, reading, and deleting immutable file blobs.
/// Implementations may target local disk, S3-compatible object storage, SFTP, SMB/CIFS, etc.
/// </summary>
public interface IBlobStorageService
{
    /// <summary>
    /// Identifies the configured storage provider (e.g. "Local", "S3", "Sftp", "Smb").
    /// </summary>
    string ProviderName { get; }

    /// <summary>
    /// Computes the canonical forward-slash-normalized blob key for a user's file version.
    /// Format: <c>{sanitizedUser}/{fileId[..2]}/{fileId}/{version}.blob</c>.
    /// </summary>
    string GetBlobKey(string username, string fileId, long version);

    /// <summary>
    /// Streams an incoming upload into temporary staging while enforcing <paramref name="maxSizeBytes"/>
    /// and computing its SHA-256 digest. Call <see cref="CommitBlobAsync"/> on success or
    /// <see cref="AbortTempUploadAsync"/> if validation or optimistic concurrency checks fail.
    /// </summary>
    Task<TempUploadResult> StageUploadAsync(
        string username,
        Stream inputStream,
        long maxSizeBytes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Discards a previously staged temporary upload (idempotent, best-effort).
    /// </summary>
    Task AbortTempUploadAsync(string tempHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes a staged upload to its permanent versioned blob key and returns that canonical key.
    /// </summary>
    Task<string> CommitBlobAsync(
        string username,
        string fileId,
        long version,
        string tempHandle,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies an existing blob to a new version slot and returns the destination canonical blob key,
    /// or <c>null</c> if the source blob does not exist.
    /// </summary>
    Task<string?> CopyBlobAsync(
        string username,
        string fileId,
        long version,
        string sourceBlobKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a blob for reading, or returns <c>null</c> if the blob does not exist.
    /// </summary>
    Task<BlobReadResult?> OpenReadAsync(
        string blobKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a blob by its key (idempotent). Hierarchical backends (local disk, SFTP, SMB)
    /// should clean up empty parent directories when appropriate.
    /// </summary>
    Task DeleteBlobAsync(string blobKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns backend disk/capacity info when available, or <c>null</c> for unbounded backends
    /// (e.g. object storage).
    /// </summary>
    Task<StorageSpaceInfo?> GetSpaceInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sweeps orphaned temporary uploads older than the retention threshold.
    /// </summary>
    Task CleanupTempUploadsAsync(CancellationToken cancellationToken = default);
}
