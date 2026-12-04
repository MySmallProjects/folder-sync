using System.Collections.Concurrent;
using FolderSyncEr.Contracts;
using FolderSyncEr.Server.Data;
using FolderSyncEr.Server.Storage;
using Microsoft.EntityFrameworkCore;

namespace FolderSyncEr.Server.Services;

public class FileService : IFileService
{
    private readonly ServerDbContext _db;
    private readonly IBlobStorageService _blobStorage;
    private readonly IConfiguration _config;
    private readonly ILogger<FileService> _logger;

    private static Task<IDisposable> AcquireUserWriteLockAsync(int userId, CancellationToken cancellationToken) =>
        UserWriteLock.AcquireAsync(userId, cancellationToken);

    public FileService(
        ServerDbContext db,
        IBlobStorageService blobStorage,
        IConfiguration config,
        ILogger<FileService> logger)
    {
        _db = db;
        _blobStorage = blobStorage;
        _config = config;
        _logger = logger;
    }

    public async Task<FileListResponse> ListFilesAsync(
        int userId,
        long? sinceSeq,
        DateTime? sinceUtc,
        bool includeDeleted,
        string? cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 1000);

        var query = _db.Files.AsNoTracking().Where(f => f.UserId == userId);

        if (!includeDeleted)
        {
            query = query.Where(f => !f.IsDeleted);
        }

        if (sinceSeq.HasValue)
        {
            query = query.Where(f => f.ChangeSeq > sinceSeq.Value);
        }
        else if (sinceUtc.HasValue)
        {
            query = query.Where(f => f.UploadedAtUtc > sinceUtc.Value);
        }

        if (!string.IsNullOrWhiteSpace(cursor) && long.TryParse(cursor, out var cursorSeq))
        {
            query = query.Where(f => f.ChangeSeq > cursorSeq);
        }

        var currentCounter = await _db.UserCounters
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .Select(c => (long?)c.LastChangeSeq)
            .FirstOrDefaultAsync(cancellationToken) ?? 0;

        var items = await query
            .OrderBy(f => f.ChangeSeq)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (items.Count > limit)
        {
            var nextItem = items[limit];
            nextCursor = nextItem.ChangeSeq.ToString();
            items = items.Take(limit).ToList();
        }

        var dtos = items.Select(ToFileDto).ToList();

        return new FileListResponse(
            dtos,
            nextCursor,
            currentCounter,
            DateTime.UtcNow
        );
    }

    public async Task<FileRecord?> GetFileByIdAsync(int userId, string fileId, CancellationToken cancellationToken)
    {
        return await _db.Files
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.UserId == userId && f.Id == fileId, cancellationToken);
    }

    public async Task<FileRecord?> GetFileByPathAsync(int userId, string path, CancellationToken cancellationToken)
    {
        if (!PathRules.TryValidatePath(path, out var normalized, out _))
        {
            return null;
        }

        var pathKey = PathRules.ToLookupKey(normalized);
        return await _db.Files
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.UserId == userId && f.PathKey == pathKey, cancellationToken);
    }

    public async Task<UploadFileResult> UploadFileAsync(UploadFileCommand command, CancellationToken cancellationToken)
    {
        if (!PathRules.TryValidatePath(command.RawPath, out var normalizedPath, out var pathError))
        {
            return new UploadFileResult(false, false, false, true, pathError, null, null);
        }

        var pathKey = PathRules.ToLookupKey(normalizedPath);
        var maxUploadBytes = _config.GetValue<long>("Storage:MaxUploadBytes", 4L * 1024 * 1024 * 1024);

        var username = await _db.Users.AsNoTracking()
            .Where(u => u.Id == command.UserId)
            .Select(u => u.Username)
            .FirstOrDefaultAsync(cancellationToken) ?? command.UserId.ToString();

        // Stream into temporary staging and compute SHA-256
        TempUploadResult tempResult;
        try
        {
            tempResult = await _blobStorage.StageUploadAsync(username, command.InputStream, maxUploadBytes, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return new UploadFileResult(false, false, false, true, ex.Message, null, null);
        }

        // Validate client-provided hash if given
        if (!string.IsNullOrWhiteSpace(command.ProvidedSha256))
        {
            var cleanProvided = command.ProvidedSha256.Trim().ToLowerInvariant().Trim('"');
            if (cleanProvided != tempResult.ComputedSha256)
            {
                await _blobStorage.AbortTempUploadAsync(tempResult.TempHandle, cancellationToken);
                return new UploadFileResult(false, false, true, false,
                    $"Hash mismatch: expected {cleanProvided}, computed {tempResult.ComputedSha256}", null, null);
            }
        }

        // Serialize DB commit per user (stream temp upload above already ran in parallel)
        using var userWriteLock = await AcquireUserWriteLockAsync(command.UserId, cancellationToken);

        // Start DB transaction for atomic commit and optimistic concurrency check
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        var existingFile = await _db.Files
            .FirstOrDefaultAsync(f => f.UserId == command.UserId && f.PathKey == pathKey, cancellationToken);

        // Precondition check: If-None-Match
        if (command.IfNoneMatch == "*")
        {
            if (existingFile != null && !existingFile.IsDeleted)
            {
                await _blobStorage.AbortTempUploadAsync(tempResult.TempHandle, cancellationToken);
                var conflictDto = CreateConflictDto(normalizedPath, command, tempResult, existingFile);
                return new UploadFileResult(false, true, false, false, "File already exists", null, conflictDto);
            }
        }

        // Precondition check: If-Match hash
        if (!string.IsNullOrWhiteSpace(command.IfMatchSha256))
        {
            var requiredHash = command.IfMatchSha256.Trim().ToLowerInvariant().Trim('"');
            if (existingFile == null || existingFile.Sha256?.ToLowerInvariant() != requiredHash)
            {
                await _blobStorage.AbortTempUploadAsync(tempResult.TempHandle, cancellationToken);
                var conflictDto = CreateConflictDto(normalizedPath, command, tempResult, existingFile);
                return new UploadFileResult(false, true, false, false, "Precondition failed: file content changed on server", null, conflictDto);
            }
        }

        // Precondition check: X-Base-Version
        if (command.BaseVersion.HasValue)
        {
            if (existingFile == null || existingFile.Version != command.BaseVersion.Value)
            {
                await _blobStorage.AbortTempUploadAsync(tempResult.TempHandle, cancellationToken);
                var conflictDto = CreateConflictDto(normalizedPath, command, tempResult, existingFile);
                return new UploadFileResult(false, true, false, false, "Precondition failed: file version mismatch", null, conflictDto);
            }
        }

        var nextSeq = await IncrementUserCounterAsync(command.UserId, cancellationToken);
        var fileId = existingFile?.Id ?? Guid.NewGuid().ToString("N");
        var newVersion = (existingFile?.Version ?? 0) + 1;

        // Publish staged upload to its final storage destination
        var relativeBlobPath = await _blobStorage.CommitBlobAsync(
            username,
            fileId,
            newVersion,
            tempResult.TempHandle,
            cancellationToken
        );

        if (existingFile == null)
        {
            existingFile = new FileRecord
            {
                Id = fileId,
                UserId = command.UserId,
                Path = normalizedPath,
                PathKey = pathKey,
                IsDirectory = false,
                Size = tempResult.Size,
                Sha256 = tempResult.ComputedSha256,
                Version = newVersion,
                LastModifiedUtc = command.LastModifiedUtc ?? DateTime.UtcNow,
                UploadedAtUtc = DateTime.UtcNow,
                UploadedByDeviceId = command.DeviceId,
                IsDeleted = false,
                DeletedAtUtc = null,
                ChangeSeq = nextSeq
            };
            _db.Files.Add(existingFile);
        }
        else
        {
            existingFile.Path = normalizedPath;
            existingFile.IsDirectory = false;
            existingFile.Size = tempResult.Size;
            existingFile.Sha256 = tempResult.ComputedSha256;
            existingFile.Version = newVersion;
            existingFile.LastModifiedUtc = command.LastModifiedUtc ?? DateTime.UtcNow;
            existingFile.UploadedAtUtc = DateTime.UtcNow;
            existingFile.UploadedByDeviceId = command.DeviceId;
            existingFile.IsDeleted = false;
            existingFile.DeletedAtUtc = null;
            existingFile.ChangeSeq = nextSeq;
        }

        // Record version for history
        var versionRecord = new FileVersionRecord
        {
            FileId = fileId,
            Version = newVersion,
            Sha256 = tempResult.ComputedSha256,
            Size = tempResult.Size,
            BlobRelativePath = relativeBlobPath,
            CreatedUtc = DateTime.UtcNow,
            DeviceId = command.DeviceId
        };
        _db.FileVersions.Add(versionRecord);

        // Prune older versions keeping last N, skipping any versions pinned by folder snapshots
        var retentionCount = _config.GetValue<int>("Storage:VersionRetentionCount", 5);
        var oldVersions = await _db.FileVersions
            .Where(v => v.FileId == fileId)
            .OrderByDescending(v => v.Version)
            .Skip(retentionCount)
            .ToListAsync(cancellationToken);

        if (oldVersions.Count > 0)
        {
            var oldIds = oldVersions.Select(v => v.Id).ToList();
            var pinnedIds = (await _db.FolderSnapshotEntries.AsNoTracking()
                .Where(e => e.FileVersionId != null && oldIds.Contains(e.FileVersionId.Value))
                .Select(e => e.FileVersionId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken))
                .ToHashSet();

            foreach (var oldVer in oldVersions)
            {
                if (pinnedIds.Contains(oldVer.Id)) continue;
                _db.FileVersions.Remove(oldVer);
                await _blobStorage.DeleteBlobAsync(oldVer.BlobRelativePath, cancellationToken);
            }
        }

        // Activity log
        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = command.UserId,
            DeviceId = command.DeviceId,
            Action = "Upload",
            Path = normalizedPath,
            Result = "Success",
            Message = $"Uploaded v{newVersion} ({tempResult.Size} bytes, sha256: {tempResult.ComputedSha256[..8]})"
        });

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new UploadFileResult(true, false, false, false, null, ToFileDto(existingFile), null);
    }

    public async Task<FileRecord> CreateDirectoryAsync(int userId, string rawPath, string? deviceId, CancellationToken cancellationToken)
    {
        if (!PathRules.TryValidatePath(rawPath, out var normalizedPath, out var pathError))
        {
            throw new ArgumentException(pathError, nameof(rawPath));
        }

        var pathKey = PathRules.ToLookupKey(normalizedPath);
        using var userWriteLock = await AcquireUserWriteLockAsync(userId, cancellationToken);

        var existing = await _db.Files.FirstOrDefaultAsync(f => f.UserId == userId && f.PathKey == pathKey, cancellationToken);
        if (existing != null)
        {
            if (existing.IsDeleted)
            {
                existing.IsDeleted = false;
                existing.DeletedAtUtc = null;
                existing.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
                await _db.SaveChangesAsync(cancellationToken);
            }
            return existing;
        }

        var nextSeq = await IncrementUserCounterAsync(userId, cancellationToken);
        var dirRecord = new FileRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Path = normalizedPath,
            PathKey = pathKey,
            IsDirectory = true,
            Size = 0,
            Sha256 = null,
            Version = 1,
            LastModifiedUtc = DateTime.UtcNow,
            UploadedAtUtc = DateTime.UtcNow,
            UploadedByDeviceId = deviceId,
            IsDeleted = false,
            ChangeSeq = nextSeq
        };
        _db.Files.Add(dirRecord);

        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = userId,
            DeviceId = deviceId,
            Action = "CreateDirectory",
            Path = normalizedPath,
            Result = "Success",
            Message = "Directory created"
        });

        await _db.SaveChangesAsync(cancellationToken);
        return dirRecord;
    }

    public async Task<DeleteFileResult> DeleteFileAsync(int userId, string fileId, string? ifMatchSha256, long? baseVersion, string? deviceId, CancellationToken cancellationToken)
    {
        using var userWriteLock = await AcquireUserWriteLockAsync(userId, cancellationToken);

        var file = await _db.Files.FirstOrDefaultAsync(f => f.UserId == userId && f.Id == fileId, cancellationToken);
        if (file == null || file.IsDeleted)
        {
            return new DeleteFileResult(false, true, false, "File not found", null);
        }

        // Precondition checks
        if (!string.IsNullOrWhiteSpace(ifMatchSha256))
        {
            var reqHash = ifMatchSha256.Trim().ToLowerInvariant().Trim('"');
            if (file.Sha256?.ToLowerInvariant() != reqHash)
            {
                var conflictDto = new ConflictDto(
                    file.Path,
                    new FileVersionInfoDto(baseVersion, reqHash, 0, null, null, deviceId, false),
                    new FileVersionInfoDto(file.Version, file.Sha256, file.Size, file.LastModifiedUtc, file.UploadedAtUtc, file.UploadedByDeviceId, file.IsDeleted)
                );
                return new DeleteFileResult(false, false, true, "File changed on server", conflictDto);
            }
        }

        if (baseVersion.HasValue && file.Version != baseVersion.Value)
        {
            var conflictDto = new ConflictDto(
                file.Path,
                new FileVersionInfoDto(baseVersion.Value, ifMatchSha256, 0, null, null, deviceId, false),
                new FileVersionInfoDto(file.Version, file.Sha256, file.Size, file.LastModifiedUtc, file.UploadedAtUtc, file.UploadedByDeviceId, file.IsDeleted)
            );
            return new DeleteFileResult(false, false, true, "File version mismatch", conflictDto);
        }

        var now = DateTime.UtcNow;
        file.IsDeleted = true;
        file.DeletedAtUtc = now;
        file.Version++;
        file.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);

        var deletedChildrenCount = 0;
        if (file.IsDirectory)
        {
            var prefix = file.PathKey + "/";
            var descendants = await _db.Files
                .Where(f => f.UserId == userId && !f.IsDeleted && f.PathKey.StartsWith(prefix))
                .ToListAsync(cancellationToken);

            foreach (var child in descendants)
            {
                child.IsDeleted = true;
                child.DeletedAtUtc = now;
                child.Version++;
                child.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
                deletedChildrenCount++;
            }
        }

        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = now,
            UserId = userId,
            DeviceId = deviceId,
            Action = "Delete",
            Path = file.Path,
            Result = "Success",
            Message = deletedChildrenCount > 0
                ? $"Tombstoned folder v{file.Version} and {deletedChildrenCount} child item(s)"
                : $"Tombstoned v{file.Version}"
        });

        await _db.SaveChangesAsync(cancellationToken);
        return new DeleteFileResult(true, false, false, null, null);
    }

    public async Task<FileRecord?> MoveFileAsync(int userId, string fromPath, string toPath, string? ifMatchSha256, string? deviceId, CancellationToken cancellationToken)
    {
        if (!PathRules.TryValidatePath(fromPath, out var normalizedFrom, out _) ||
            !PathRules.TryValidatePath(toPath, out var normalizedTo, out _))
        {
            return null;
        }

        var fromKey = PathRules.ToLookupKey(normalizedFrom);
        var toKey = PathRules.ToLookupKey(normalizedTo);
        if (fromKey == toKey)
        {
            return null;
        }

        using var userWriteLock = await AcquireUserWriteLockAsync(userId, cancellationToken);

        var file = await _db.Files.FirstOrDefaultAsync(f => f.UserId == userId && f.PathKey == fromKey && !f.IsDeleted, cancellationToken);
        var prefix = fromKey + "/";
        var descendants = await _db.Files
            .Where(f => f.UserId == userId && !f.IsDeleted && f.PathKey.StartsWith(prefix))
            .ToListAsync(cancellationToken);

        if (file == null && descendants.Count == 0)
        {
            return null;
        }

        if (file != null && !string.IsNullOrWhiteSpace(ifMatchSha256) && file.Sha256 != ifMatchSha256.Trim().ToLowerInvariant().Trim('"'))
        {
            return null;
        }

        // Compute all target keys and verify no active record occupies any of them
        var targetKeys = new List<string> { toKey };
        var descendantPlan = new List<(FileRecord Record, string NewPath, string NewKey)>();
        foreach (var desc in descendants)
        {
            var suffix = desc.Path.Length > normalizedFrom.Length ? desc.Path[normalizedFrom.Length..] : string.Empty;
            var newDescPath = normalizedTo + suffix;
            var newDescKey = PathRules.ToLookupKey(newDescPath);
            descendantPlan.Add((desc, newDescPath, newDescKey));
            targetKeys.Add(newDescKey);
        }

        var movingIds = new HashSet<string>(descendants.Select(d => d.Id));
        if (file != null) movingIds.Add(file.Id);

        var conflictingActive = await _db.Files.AsNoTracking()
            .AnyAsync(f => f.UserId == userId && !f.IsDeleted && targetKeys.Contains(f.PathKey) && !movingIds.Contains(f.Id), cancellationToken);
        if (conflictingActive)
        {
            return null; // Target already exists
        }

        // Remove any soft-deleted tombstones sitting at the target paths so the (UserId, PathKey) unique index is satisfied
        var conflictingTombstones = await _db.Files
            .Where(f => f.UserId == userId && f.IsDeleted && targetKeys.Contains(f.PathKey) && !movingIds.Contains(f.Id))
            .ToListAsync(cancellationToken);
        if (conflictingTombstones.Count > 0)
        {
            _db.Files.RemoveRange(conflictingTombstones);
            await _db.SaveChangesAsync(cancellationToken);
        }

        if (file == null)
        {
            // Implicit directory being renamed: materialize directory record at normalizedTo
            file = new FileRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                UserId = userId,
                Path = normalizedTo,
                PathKey = toKey,
                IsDirectory = true,
                Size = 0,
                Sha256 = null,
                Version = 1,
                LastModifiedUtc = DateTime.UtcNow,
                UploadedAtUtc = DateTime.UtcNow,
                UploadedByDeviceId = deviceId,
                IsDeleted = false,
                ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken)
            };
            _db.Files.Add(file);
        }
        else
        {
            file.Path = normalizedTo;
            file.PathKey = toKey;
            file.Version++;
            file.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
        }

        foreach (var (desc, newDescPath, newDescKey) in descendantPlan)
        {
            desc.Path = newDescPath;
            desc.PathKey = newDescKey;
            desc.Version++;
            desc.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
        }

        // If a top-level folder was renamed to another top-level name, keep its snapshots linked to the new name
        if (file.IsDirectory && !normalizedFrom.Contains('/') && !normalizedTo.Contains('/'))
        {
            var folderSnapshots = await _db.FolderSnapshots
                .Include(s => s.Entries)
                .Where(s => s.UserId == userId && s.FolderPathKey == fromKey)
                .ToListAsync(cancellationToken);

            foreach (var snap in folderSnapshots)
            {
                var oldSnapFolder = snap.FolderPath;
                snap.FolderPath = normalizedTo;
                snap.FolderPathKey = toKey;

                foreach (var entry in snap.Entries)
                {
                    if (entry.RelativePath.StartsWith(oldSnapFolder + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        var suffix = entry.RelativePath[oldSnapFolder.Length..];
                        entry.RelativePath = normalizedTo + suffix;
                        entry.PathKey = PathRules.ToLookupKey(entry.RelativePath);
                    }
                    else if (string.Equals(entry.PathKey, fromKey, StringComparison.Ordinal))
                    {
                        entry.RelativePath = normalizedTo;
                        entry.PathKey = toKey;
                    }
                }
            }
        }

        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = userId,
            DeviceId = deviceId,
            Action = "Move",
            Path = $"{normalizedFrom} -> {normalizedTo}",
            Result = "Success",
            Message = descendantPlan.Count > 0
                ? $"Moved folder to {normalizedTo} ({descendantPlan.Count} child item(s))"
                : $"Moved to {normalizedTo}"
        });

        await _db.SaveChangesAsync(cancellationToken);
        return file;
    }

    public async Task<FileRecord?> PatchLastModifiedAsync(int userId, string fileId, DateTime lastModifiedUtc, CancellationToken cancellationToken)
    {
        using var userWriteLock = await AcquireUserWriteLockAsync(userId, cancellationToken);

        var file = await _db.Files.FirstOrDefaultAsync(f => f.UserId == userId && f.Id == fileId && !f.IsDeleted, cancellationToken);
        if (file == null) return null;

        file.LastModifiedUtc = lastModifiedUtc;
        file.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return file;
    }

    public async Task<StorageInfoDto> GetStorageInfoAsync(int userId, CancellationToken cancellationToken)
    {
        var space = await _blobStorage.GetSpaceInfoAsync(cancellationToken);
        var breakdown = await StorageUsageCalculator.CalculateAsync(_db, _config, userId, cancellationToken);
        var quota = breakdown.EffectiveQuotaBytes;

        if (space != null)
        {
            return new StorageInfoDto(
                space.TotalBytes,
                space.UsedBytes,
                quota,
                breakdown.ActiveUsedSpace,
                breakdown.SnapshotsUsedSpace,
                breakdown.OtherUsedSpace,
                breakdown.TrashUsedSpace,
                breakdown.VersionHistoryUsedSpace);
        }

        // Unbounded backends (e.g. S3) do not have a fixed drive size; fall back to DB-tracked usage
        var totalBytes = quota ?? Math.Max(breakdown.TotalUsedSpace, 1_000_000_000_000L);
        return new StorageInfoDto(
            totalBytes,
            breakdown.TotalUsedSpace,
            quota,
            breakdown.ActiveUsedSpace,
            breakdown.SnapshotsUsedSpace,
            breakdown.OtherUsedSpace,
            breakdown.TrashUsedSpace,
            breakdown.VersionHistoryUsedSpace);
    }

    private async Task<long> IncrementUserCounterAsync(int userId, CancellationToken cancellationToken)
    {
        var counter = await _db.UserCounters.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (counter == null)
        {
            counter = new UserCounter { UserId = userId, LastChangeSeq = 1 };
            _db.UserCounters.Add(counter);
        }
        else
        {
            counter.LastChangeSeq++;
        }
        await _db.SaveChangesAsync(cancellationToken);
        return counter.LastChangeSeq;
    }

    private static ConflictDto CreateConflictDto(string path, UploadFileCommand cmd, TempUploadResult temp, FileRecord? server)
    {
        var clientInfo = new FileVersionInfoDto(
            cmd.BaseVersion,
            temp.ComputedSha256,
            temp.Size,
            cmd.LastModifiedUtc,
            DateTime.UtcNow,
            cmd.DeviceId,
            false
        );

        var serverInfo = server == null
            ? new FileVersionInfoDto(null, null, 0, null, null, null, true)
            : new FileVersionInfoDto(
                server.Version,
                server.Sha256,
                server.Size,
                server.LastModifiedUtc,
                server.UploadedAtUtc,
                server.UploadedByDeviceId,
                server.IsDeleted
            );

        return new ConflictDto(path, clientInfo, serverInfo);
    }

    private static FileDto ToFileDto(FileRecord f) => new(
        f.Id,
        f.Path,
        f.IsDirectory,
        f.Size,
        f.Sha256,
        f.Version,
        f.LastModifiedUtc,
        f.UploadedAtUtc,
        f.UploadedByDeviceId,
        f.IsDeleted,
        f.ChangeSeq
    );
}

