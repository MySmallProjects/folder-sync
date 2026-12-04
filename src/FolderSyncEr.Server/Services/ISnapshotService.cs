using FolderSyncEr.Contracts;

namespace FolderSyncEr.Server.Services;

public enum SnapshotOpStatus
{
    Ok,
    NotFound,
    BadRequest,
    Conflict
}

public sealed record SnapshotOpResult<T>(
    SnapshotOpStatus Status,
    T? Value,
    string? Error
)
{
    public bool Success => Status == SnapshotOpStatus.Ok;
    public static SnapshotOpResult<T> Ok(T value) => new(SnapshotOpStatus.Ok, value, null);
    public static SnapshotOpResult<T> Fail(SnapshotOpStatus status, string error) => new(status, default, error);
}

public interface ISnapshotService
{
    Task<IReadOnlyList<SnapshotFolderDto>> ListFoldersAsync(int userId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SnapshotDto>> ListSnapshotsAsync(int userId, string folderPath, CancellationToken cancellationToken);
    Task<SnapshotOpResult<SnapshotDto>> CreateSnapshotAsync(int userId, string folderPath, string name, string? deviceId, CancellationToken cancellationToken);
    Task<SnapshotOpResult<SnapshotDto>> RenameSnapshotAsync(int userId, string snapshotId, string newName, string? deviceId, CancellationToken cancellationToken);
    Task<SnapshotOpResult<SnapshotRestorePreviewDto>> GetRestorePreviewAsync(int userId, string snapshotId, CancellationToken cancellationToken);
    Task<SnapshotOpResult<SnapshotRestoreResultDto>> RestoreSnapshotAsync(int userId, string snapshotId, string? deviceId, CancellationToken cancellationToken);
    Task<SnapshotOpResult<DeleteSnapshotsResultDto>> DeleteSnapshotAsync(int userId, string snapshotId, string? deviceId, CancellationToken cancellationToken);
    Task<SnapshotOpResult<DeleteSnapshotsResultDto>> DeleteAllSnapshotsAsync(int userId, string folderPath, string? deviceId, CancellationToken cancellationToken);
    Task<(Stream? ZipStream, string? DownloadFileName, string? Error)> ExportSnapshotZipAsync(int userId, string snapshotId, string? deviceId, CancellationToken cancellationToken);
}
