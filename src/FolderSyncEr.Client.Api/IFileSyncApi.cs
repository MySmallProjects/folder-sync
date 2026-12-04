using FolderSyncEr.Contracts;

namespace FolderSyncEr.Client.Api;

public record ApiConnectionStatus(
    bool IsConnected,
    string Status,
    string Version,
    DateTime? ServerTimeUtc,
    long LatencyMs,
    string? ErrorMessage,
    DateTime? CompiledUtc = null
);

public record UploadResult(
    bool IsSuccess,
    bool IsConflict,
    bool IsHashMismatch,
    FileDto? File,
    ConflictDto? Conflict,
    string? ErrorMessage
);

/// <summary>Outcome of a restore / permanent-delete call against the server trash.</summary>
public record TrashActionResult<T>(
    bool IsSuccess,
    bool IsConflict,
    bool IsNotFound,
    T? Value,
    string? ErrorMessage
);

/// <summary>Outcome of a snapshot API call.</summary>
public record SnapshotActionResult<T>(
    bool IsSuccess,
    bool IsNotFound,
    T? Value,
    string? ErrorMessage
);

public interface IFileSyncApi
{
    string ServerUrl { get; set; }

    Task<ApiConnectionStatus> CheckConnectionAsync(CancellationToken ct = default);
    Task<LoginResponse> LoginAsync(string username, string password, string deviceName, CancellationToken ct = default);
    Task LogoutAsync(CancellationToken ct = default);
    Task<UserDto?> GetMeAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeviceDto>>(Array.Empty<DeviceDto>());
    Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken ct = default) => Task.FromResult(true);

    Task<FileListResponse> ListFilesAsync(
        long? sinceSeq = null,
        DateTime? since = null,
        bool includeDeleted = false,
        string? cursor = null,
        int limit = 1000,
        CancellationToken ct = default);

    Task<FileDto?> GetFileMetaByPathAsync(string path, CancellationToken ct = default);
    Task<FileDto?> GetFileMetaByIdAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<FileVersionDto>> GetFileVersionsAsync(string id, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<FileVersionDto>>(Array.Empty<FileVersionDto>());
    Task<Stream> DownloadFileStreamAsync(string id, (long from, long? to)? range = null, CancellationToken ct = default);

    Task<UploadResult> UploadFileStreamAsync(
        string path,
        Stream contentStream,
        string? sha256Hex = null,
        string? ifMatchSha256 = null,
        string? ifNoneMatch = null,
        long? baseVersion = null,
        DateTime? lastModifiedUtc = null,
        CancellationToken ct = default);

    Task<FileDto> CreateDirectoryAsync(string path, CancellationToken ct = default);
    Task<bool> DeleteFileAsync(string id, string? ifMatchSha256 = null, long? baseVersion = null, CancellationToken ct = default);
    Task<FileDto?> MoveFileAsync(string fromPath, string toPath, string? ifMatchSha256 = null, CancellationToken ct = default);
    Task<StorageInfoDto> GetStorageInfoAsync(CancellationToken ct = default);
    Task<Stream> ExportFolderZipAsync(CancellationToken ct = default);

    // Deleted items (trash)
    Task<IReadOnlyList<DeletedItemDto>> ListDeletedItemsAsync(CancellationToken ct = default);
    Task<TrashActionResult<RestoreResponse>> RestoreDeletedItemAsync(string id, string? targetPath = null, CancellationToken ct = default);
    Task<TrashActionResult<PurgeResponse>> PurgeDeletedItemAsync(string id, CancellationToken ct = default);
    Task<PurgeResponse> EmptyTrashAsync(CancellationToken ct = default);

    // Hierarchical folder snapshots
    Task<IReadOnlyList<SnapshotFolderDto>> ListSnapshotFoldersAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SnapshotFolderDto>>(Array.Empty<SnapshotFolderDto>());
    Task<IReadOnlyList<SnapshotDto>> ListFolderSnapshotsAsync(string folderPath, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SnapshotDto>>(Array.Empty<SnapshotDto>());
    Task<SnapshotActionResult<SnapshotDto>> CreateSnapshotAsync(string folderPath, string name, CancellationToken ct = default)
        => Task.FromResult(new SnapshotActionResult<SnapshotDto>(false, false, null, "Not implemented."));
    Task<SnapshotActionResult<SnapshotDto>> RenameSnapshotAsync(string snapshotId, string newName, CancellationToken ct = default)
        => Task.FromResult(new SnapshotActionResult<SnapshotDto>(false, false, null, "Not implemented."));
    Task<SnapshotActionResult<SnapshotRestorePreviewDto>> GetSnapshotRestorePreviewAsync(string snapshotId, CancellationToken ct = default)
        => Task.FromResult(new SnapshotActionResult<SnapshotRestorePreviewDto>(false, false, null, "Not implemented."));
    Task<SnapshotActionResult<SnapshotRestoreResultDto>> RestoreSnapshotAsync(string snapshotId, CancellationToken ct = default)
        => Task.FromResult(new SnapshotActionResult<SnapshotRestoreResultDto>(false, false, null, "Not implemented."));
    Task<SnapshotActionResult<DeleteSnapshotsResultDto>> DeleteSnapshotAsync(string snapshotId, CancellationToken ct = default)
        => Task.FromResult(new SnapshotActionResult<DeleteSnapshotsResultDto>(false, false, null, "Not implemented."));
    Task<SnapshotActionResult<DeleteSnapshotsResultDto>> DeleteAllSnapshotsAsync(string folderPath, CancellationToken ct = default)
        => Task.FromResult(new SnapshotActionResult<DeleteSnapshotsResultDto>(false, false, null, "Not implemented."));
    Task<Stream> ExportSnapshotZipAsync(string snapshotId, CancellationToken ct = default)
        => throw new NotSupportedException("Snapshot export not implemented.");
    Task<PagedResult<ActivityLogDto>> GetLogsAsync(
        int page = 1,
        int pageSize = 50,
        string? action = null,
        string? result = null,
        string? path = null,
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        CancellationToken ct = default);
}

