using System.IO.Compression;
using FolderSyncEr.Contracts;
using FolderSyncEr.Server.Data;
using FolderSyncEr.Server.Storage;
using Microsoft.EntityFrameworkCore;

namespace FolderSyncEr.Server.Services;

public class SnapshotService : ISnapshotService
{
    public const int MaxSnapshotNameLength = 100;

    private readonly ServerDbContext _db;
    private readonly IBlobStorageService _blobStorage;
    private readonly IConfiguration _config;
    private readonly ILogger<SnapshotService> _logger;

    public SnapshotService(
        ServerDbContext db,
        IBlobStorageService blobStorage,
        IConfiguration config,
        ILogger<SnapshotService> logger)
    {
        _db = db;
        _blobStorage = blobStorage;
        _config = config;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SnapshotFolderDto>> ListFoldersAsync(int userId, CancellationToken cancellationToken)
    {
        // 1. Discover all active top-level folders (explicit directory records + implicit prefixes from active files)
        var activeItems = await _db.Files.AsNoTracking()
            .Where(f => f.UserId == userId && !f.IsDeleted)
            .Select(f => new { f.Path, f.PathKey, f.IsDirectory })
            .ToListAsync(cancellationToken);

        var activeTopFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in activeItems)
        {
            var slashIdx = item.Path.IndexOf('/');
            if (slashIdx > 0)
            {
                var topName = item.Path[..slashIdx];
                var topKey = PathRules.ToLookupKey(topName);
                activeTopFolders.TryAdd(topKey, topName);
            }
            else if (item.IsDirectory)
            {
                activeTopFolders[item.PathKey] = item.Path;
            }
        }

        // 2. Load all snapshots for this user
        var snapshots = await _db.FolderSnapshots.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => new { s.Id, s.FolderPath, s.FolderPathKey, s.CreatedUtc })
            .ToListAsync(cancellationToken);

        // 3. Compute active live FileVersionIds so we don't count active files as snapshot cost
        var activeVersionIds = await GetActiveLiveVersionIdsAsync(userId, cancellationToken);

        // 4. Load snapshot -> pinned FileVersionId mappings
        var snapshotIds = snapshots.Select(s => s.Id).ToList();
        var snapEntries = snapshotIds.Count == 0
            ? new List<(string SnapshotId, int FileVersionId)>()
            : (await _db.FolderSnapshotEntries.AsNoTracking()
                .Where(e => snapshotIds.Contains(e.SnapshotId) && e.FileVersionId != null)
                .Select(e => new { e.SnapshotId, FileVersionId = e.FileVersionId!.Value })
                .ToListAsync(cancellationToken))
                .Select(x => (x.SnapshotId, x.FileVersionId))
                .ToList();

        var snapToFolder = snapshots.ToDictionary(s => s.Id, s => s.FolderPathKey, StringComparer.Ordinal);
        var folderToVersionIds = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var allPinnedVersionIds = new HashSet<int>();

        foreach (var (snapId, verId) in snapEntries)
        {
            if (activeVersionIds.Contains(verId)) continue;
            if (!snapToFolder.TryGetValue(snapId, out var fKey)) continue;

            if (!folderToVersionIds.TryGetValue(fKey, out var set))
            {
                set = new HashSet<int>();
                folderToVersionIds[fKey] = set;
            }
            set.Add(verId);
            allPinnedVersionIds.Add(verId);
        }

        var versionSizes = allPinnedVersionIds.Count == 0
            ? new Dictionary<int, long>()
            : await _db.FileVersions.AsNoTracking()
                .Where(v => allPinnedVersionIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.Size, cancellationToken);

        // 5. Merge active top-level folders + deleted folders that still have snapshots
        var allFolderKeys = new HashSet<string>(activeTopFolders.Keys, StringComparer.Ordinal);
        var snapGroups = snapshots
            .GroupBy(s => s.FolderPathKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var fKey in snapGroups.Keys)
        {
            allFolderKeys.Add(fKey);
        }

        var result = new List<SnapshotFolderDto>(allFolderKeys.Count);
        foreach (var fKey in allFolderKeys)
        {
            var isDeleted = !activeTopFolders.TryGetValue(fKey, out var displayPath);
            snapGroups.TryGetValue(fKey, out var folderSnaps);
            if (isDeleted)
            {
                displayPath = folderSnaps?.FirstOrDefault()?.FolderPath ?? fKey;
            }

            long totalSnapBytes = 0;
            if (folderToVersionIds.TryGetValue(fKey, out var vIds))
            {
                foreach (var vid in vIds)
                {
                    if (versionSizes.TryGetValue(vid, out var sz))
                    {
                        totalSnapBytes += sz;
                    }
                }
            }

            result.Add(new SnapshotFolderDto(
                displayPath!,
                folderSnaps?.Count ?? 0,
                totalSnapBytes,
                isDeleted,
                folderSnaps?.Max(s => (DateTime?)s.CreatedUtc)
            ));
        }

        return result
            .OrderBy(r => r.IsFolderDeleted)
            .ThenBy(r => r.FolderPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<SnapshotDto>> ListSnapshotsAsync(int userId, string folderPath, CancellationToken cancellationToken)
    {
        if (!TryNormalizeTopLevelFolder(folderPath, out _, out var folderKey, out _))
        {
            return Array.Empty<SnapshotDto>();
        }

        var snapshots = await _db.FolderSnapshots.AsNoTracking()
            .Where(s => s.UserId == userId && s.FolderPathKey == folderKey)
            .OrderByDescending(s => s.SequenceNumber)
            .ToListAsync(cancellationToken);

        if (snapshots.Count == 0)
        {
            return Array.Empty<SnapshotDto>();
        }

        var activeVersionIds = await GetActiveLiveVersionIdsAsync(userId, cancellationToken);

        // Load all pinned version references across ALL snapshots of this user so ExclusiveSizeBytes is exact
        var allUserSnapEntries = await _db.FolderSnapshotEntries.AsNoTracking()
            .Where(e => e.FileVersionId != null && e.Snapshot!.UserId == userId)
            .Select(e => new { e.SnapshotId, FileVersionId = e.FileVersionId!.Value })
            .ToListAsync(cancellationToken);

        var versionRefCount = new Dictionary<int, int>();
        var snapToVersions = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var entry in allUserSnapEntries)
        {
            if (!snapToVersions.TryGetValue(entry.SnapshotId, out var set))
            {
                set = new HashSet<int>();
                snapToVersions[entry.SnapshotId] = set;
            }
            if (set.Add(entry.FileVersionId))
            {
                versionRefCount[entry.FileVersionId] = versionRefCount.GetValueOrDefault(entry.FileVersionId) + 1;
            }
        }

        var exclusiveCandidateIds = new HashSet<int>();
        foreach (var snap in snapshots)
        {
            if (!snapToVersions.TryGetValue(snap.Id, out var set)) continue;
            foreach (var vid in set)
            {
                if (!activeVersionIds.Contains(vid) && versionRefCount.GetValueOrDefault(vid) == 1)
                {
                    exclusiveCandidateIds.Add(vid);
                }
            }
        }

        var versionSizes = exclusiveCandidateIds.Count == 0
            ? new Dictionary<int, long>()
            : await _db.FileVersions.AsNoTracking()
                .Where(v => exclusiveCandidateIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.Size, cancellationToken);

        return snapshots.Select(s =>
        {
            long exclusiveBytes = 0;
            if (snapToVersions.TryGetValue(s.Id, out var set))
            {
                foreach (var vid in set)
                {
                    if (!activeVersionIds.Contains(vid)
                        && versionRefCount.GetValueOrDefault(vid) == 1
                        && versionSizes.TryGetValue(vid, out var sz))
                    {
                        exclusiveBytes += sz;
                    }
                }
            }

            return new SnapshotDto(
                s.Id,
                s.FolderPath,
                s.Name,
                s.SequenceNumber,
                s.FileCount,
                s.DirectoryCount,
                s.LogicalSizeBytes,
                exclusiveBytes,
                s.CreatedUtc,
                s.CreatedByDeviceId,
                s.CreatedByDeviceName
            );
        }).ToList();
    }

    public async Task<SnapshotOpResult<SnapshotDto>> CreateSnapshotAsync(
        int userId,
        string folderPath,
        string name,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeTopLevelFolder(folderPath, out var normalizedFolder, out var folderKey, out var folderError))
        {
            return SnapshotOpResult<SnapshotDto>.Fail(SnapshotOpStatus.BadRequest, folderError!);
        }

        if (!TryValidateSnapshotName(name, out var cleanName, out var nameError))
        {
            return SnapshotOpResult<SnapshotDto>.Fail(SnapshotOpStatus.BadRequest, nameError!);
        }

        using var userWriteLock = await UserWriteLock.AcquireAsync(userId, cancellationToken);

        var rootDir = await _db.Files.AsNoTracking()
            .FirstOrDefaultAsync(f => f.UserId == userId && f.PathKey == folderKey && !f.IsDeleted, cancellationToken);

        if (rootDir != null && !rootDir.IsDirectory)
        {
            return SnapshotOpResult<SnapshotDto>.Fail(SnapshotOpStatus.BadRequest, $"'{normalizedFolder}' is a file, not a folder.");
        }

        var prefix = folderKey + "/";
        var descendants = await _db.Files.AsNoTracking()
            .Where(f => f.UserId == userId && !f.IsDeleted && f.PathKey.StartsWith(prefix))
            .OrderBy(f => f.PathKey)
            .ToListAsync(cancellationToken);

        if (rootDir == null && descendants.Count == 0)
        {
            return SnapshotOpResult<SnapshotDto>.Fail(SnapshotOpStatus.NotFound, $"Top-level folder '{normalizedFolder}' not found.");
        }

        var canonicalFolderPath = rootDir?.Path ?? normalizedFolder;

        // Look up current FileVersionRecord for every active file under this folder
        var fileItems = descendants.Where(d => !d.IsDirectory).ToList();
        var fileIds = fileItems.Select(f => f.Id).ToList();
        var versions = fileIds.Count == 0
            ? new List<FileVersionRecord>()
            : await _db.FileVersions.AsNoTracking()
                .Where(v => fileIds.Contains(v.FileId))
                .ToListAsync(cancellationToken);

        var versionLookup = versions
            .GroupBy(v => (v.FileId, v.Version))
            .ToDictionary(g => g.Key, g => g.First());

        var lastSeq = await _db.FolderSnapshots.AsNoTracking()
            .Where(s => s.UserId == userId && s.FolderPathKey == folderKey)
            .Select(s => (int?)s.SequenceNumber)
            .MaxAsync(cancellationToken) ?? 0;

        string? deviceName = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            deviceName = await _db.Devices.AsNoTracking()
                .Where(d => d.UserId == userId && d.Id == deviceId)
                .Select(d => d.Name)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var snapshotId = Guid.NewGuid().ToString("N");
        var entries = new List<FolderSnapshotEntry>(descendants.Count);
        int fileCount = 0;
        int dirCount = 0;
        long logicalBytes = 0;

        foreach (var item in descendants)
        {
            if (item.IsDirectory)
            {
                dirCount++;
                entries.Add(new FolderSnapshotEntry
                {
                    SnapshotId = snapshotId,
                    RelativePath = item.Path,
                    PathKey = item.PathKey,
                    IsDirectory = true,
                    FileId = item.Id,
                    FileVersionId = null,
                    Version = item.Version,
                    BlobRelativePath = null,
                    Sha256 = null,
                    Size = 0,
                    LastModifiedUtc = item.LastModifiedUtc
                });
            }
            else
            {
                versionLookup.TryGetValue((item.Id, item.Version), out var verRecord);
                fileCount++;
                logicalBytes += item.Size;
                entries.Add(new FolderSnapshotEntry
                {
                    SnapshotId = snapshotId,
                    RelativePath = item.Path,
                    PathKey = item.PathKey,
                    IsDirectory = false,
                    FileId = item.Id,
                    FileVersionId = verRecord?.Id,
                    Version = item.Version,
                    BlobRelativePath = verRecord?.BlobRelativePath,
                    Sha256 = item.Sha256 ?? verRecord?.Sha256,
                    Size = item.Size,
                    LastModifiedUtc = item.LastModifiedUtc
                });
            }
        }

        var snapshot = new FolderSnapshot
        {
            Id = snapshotId,
            UserId = userId,
            FolderPath = canonicalFolderPath,
            FolderPathKey = folderKey,
            Name = cleanName,
            SequenceNumber = lastSeq + 1,
            FileCount = fileCount,
            DirectoryCount = dirCount,
            LogicalSizeBytes = logicalBytes,
            CreatedUtc = DateTime.UtcNow,
            CreatedByDeviceId = deviceId,
            CreatedByDeviceName = deviceName,
            Entries = entries
        };

        _db.FolderSnapshots.Add(snapshot);
        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = userId,
            DeviceId = deviceId,
            Action = "Snapshot",
            Path = canonicalFolderPath,
            Result = "Success",
            Message = $"Created snapshot '{cleanName}' (#{snapshot.SequenceNumber}, {fileCount} file(s), {dirCount} folder(s))"
        });

        await _db.SaveChangesAsync(cancellationToken);

        return SnapshotOpResult<SnapshotDto>.Ok(new SnapshotDto(
            snapshot.Id,
            snapshot.FolderPath,
            snapshot.Name,
            snapshot.SequenceNumber,
            snapshot.FileCount,
            snapshot.DirectoryCount,
            snapshot.LogicalSizeBytes,
            0, // Newly created snapshot shares all blobs with live active files
            snapshot.CreatedUtc,
            snapshot.CreatedByDeviceId,
            snapshot.CreatedByDeviceName
        ));
    }

    public async Task<SnapshotOpResult<SnapshotDto>> RenameSnapshotAsync(
        int userId,
        string snapshotId,
        string newName,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        if (!TryValidateSnapshotName(newName, out var cleanName, out var nameError))
        {
            return SnapshotOpResult<SnapshotDto>.Fail(SnapshotOpStatus.BadRequest, nameError!);
        }

        using var userWriteLock = await UserWriteLock.AcquireAsync(userId, cancellationToken);

        var snapshot = await _db.FolderSnapshots
            .FirstOrDefaultAsync(s => s.UserId == userId && s.Id == snapshotId, cancellationToken);
        if (snapshot == null)
        {
            return SnapshotOpResult<SnapshotDto>.Fail(SnapshotOpStatus.NotFound, "Snapshot not found.");
        }

        var oldName = snapshot.Name;
        snapshot.Name = cleanName;

        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = userId,
            DeviceId = deviceId,
            Action = "Snapshot",
            Path = snapshot.FolderPath,
            Result = "Success",
            Message = $"Renamed snapshot '{oldName}' to '{cleanName}'"
        });

        await _db.SaveChangesAsync(cancellationToken);

        var list = await ListSnapshotsAsync(userId, snapshot.FolderPath, cancellationToken);
        var updated = list.First(s => s.Id == snapshot.Id);
        return SnapshotOpResult<SnapshotDto>.Ok(updated);
    }

    public async Task<SnapshotOpResult<SnapshotRestorePreviewDto>> GetRestorePreviewAsync(
        int userId,
        string snapshotId,
        CancellationToken cancellationToken)
    {
        var snapshot = await _db.FolderSnapshots.AsNoTracking()
            .Include(s => s.Entries)
            .FirstOrDefaultAsync(s => s.UserId == userId && s.Id == snapshotId, cancellationToken);

        if (snapshot == null)
        {
            return SnapshotOpResult<SnapshotRestorePreviewDto>.Fail(SnapshotOpStatus.NotFound, "Snapshot not found.");
        }

        var newerSnapshots = await _db.FolderSnapshots.AsNoTracking()
            .Where(s => s.UserId == userId
                && s.FolderPathKey == snapshot.FolderPathKey
                && s.SequenceNumber > snapshot.SequenceNumber)
            .OrderBy(s => s.SequenceNumber)
            .Select(s => s.Name)
            .ToListAsync(cancellationToken);

        var prefix = snapshot.FolderPathKey + "/";
        var activeFiles = await _db.Files.AsNoTracking()
            .Where(f => f.UserId == userId && !f.IsDeleted && !f.IsDirectory && f.PathKey.StartsWith(prefix))
            .ToDictionaryAsync(f => f.PathKey, f => f.Sha256, StringComparer.Ordinal, cancellationToken);

        var snapFileEntries = snapshot.Entries.Where(e => !e.IsDirectory).ToList();
        var snapFileKeys = snapFileEntries.Select(e => e.PathKey).ToHashSet(StringComparer.Ordinal);

        int toOverwrite = 0;
        int toRestore = 0;
        foreach (var entry in snapFileEntries)
        {
            if (activeFiles.TryGetValue(entry.PathKey, out var currentSha))
            {
                if (!string.Equals(currentSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    toOverwrite++;
                }
            }
            else
            {
                toRestore++;
            }
        }

        int toRemove = activeFiles.Keys.Count(k => !snapFileKeys.Contains(k));

        return SnapshotOpResult<SnapshotRestorePreviewDto>.Ok(new SnapshotRestorePreviewDto(
            snapshot.Id,
            snapshot.Name,
            snapshot.FolderPath,
            newerSnapshots,
            toOverwrite,
            toRestore,
            toRemove
        ));
    }

    public async Task<SnapshotOpResult<SnapshotRestoreResultDto>> RestoreSnapshotAsync(
        int userId,
        string snapshotId,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        using var userWriteLock = await UserWriteLock.AcquireAsync(userId, cancellationToken);

        var snapshot = await _db.FolderSnapshots
            .Include(s => s.Entries)
            .FirstOrDefaultAsync(s => s.UserId == userId && s.Id == snapshotId, cancellationToken);

        if (snapshot == null)
        {
            return SnapshotOpResult<SnapshotRestoreResultDto>.Fail(SnapshotOpStatus.NotFound, "Snapshot not found.");
        }

        var username = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.Username)
            .FirstOrDefaultAsync(cancellationToken) ?? userId.ToString();

        var newerSnapshots = await _db.FolderSnapshots
            .Include(s => s.Entries)
            .Where(s => s.UserId == userId
                && s.FolderPathKey == snapshot.FolderPathKey
                && s.SequenceNumber > snapshot.SequenceNumber)
            .ToListAsync(cancellationToken);

        var candidateGcVersionIds = newerSnapshots
            .SelectMany(s => s.Entries)
            .Where(e => e.FileVersionId != null)
            .Select(e => e.FileVersionId!.Value)
            .ToHashSet();

        var folderKey = snapshot.FolderPathKey;
        var prefix = folderKey + "/";
        var now = DateTime.UtcNow;

        var existingAll = await _db.Files
            .Where(f => f.UserId == userId && (f.PathKey == folderKey || f.PathKey.StartsWith(prefix)))
            .ToListAsync(cancellationToken);

        var existingByKey = existingAll.ToDictionary(f => f.PathKey, StringComparer.Ordinal);
        var entryByKey = snapshot.Entries.ToDictionary(e => e.PathKey, StringComparer.Ordinal);

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        // 1. Ensure top-level folder exists and is active
        if (!existingByKey.TryGetValue(folderKey, out var rootDir))
        {
            rootDir = new FileRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                UserId = userId,
                Path = snapshot.FolderPath,
                PathKey = folderKey,
                IsDirectory = true,
                Size = 0,
                Sha256 = null,
                Version = 1,
                LastModifiedUtc = now,
                UploadedAtUtc = now,
                UploadedByDeviceId = deviceId,
                IsDeleted = false,
                DeletedAtUtc = null,
                ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken)
            };
            _db.Files.Add(rootDir);
            existingByKey[folderKey] = rootDir;
        }
        else if (rootDir.IsDeleted || !rootDir.IsDirectory)
        {
            rootDir.Path = snapshot.FolderPath;
            rootDir.IsDirectory = true;
            rootDir.Size = 0;
            rootDir.Sha256 = null;
            rootDir.IsDeleted = false;
            rootDir.DeletedAtUtc = null;
            rootDir.Version++;
            rootDir.UploadedAtUtc = now;
            rootDir.UploadedByDeviceId = deviceId;
            rootDir.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
        }

        // 2. Soft-delete any active descendants that are NOT in the snapshot
        int filesRemoved = 0;
        foreach (var existing in existingAll.Where(f => f.PathKey != folderKey && !f.IsDeleted))
        {
            if (!entryByKey.ContainsKey(existing.PathKey))
            {
                existing.IsDeleted = true;
                existing.DeletedAtUtc = now;
                existing.Version++;
                existing.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
                if (!existing.IsDirectory)
                {
                    filesRemoved++;
                }
            }
        }

        // 3. Restore directories (shallow-to-deep)
        foreach (var dirEntry in snapshot.Entries.Where(e => e.IsDirectory).OrderBy(e => e.PathKey.Length))
        {
            if (!existingByKey.TryGetValue(dirEntry.PathKey, out var existing))
            {
                var created = new FileRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    UserId = userId,
                    Path = dirEntry.RelativePath,
                    PathKey = dirEntry.PathKey,
                    IsDirectory = true,
                    Size = 0,
                    Sha256 = null,
                    Version = 1,
                    LastModifiedUtc = dirEntry.LastModifiedUtc,
                    UploadedAtUtc = now,
                    UploadedByDeviceId = deviceId,
                    IsDeleted = false,
                    DeletedAtUtc = null,
                    ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken)
                };
                _db.Files.Add(created);
                existingByKey[dirEntry.PathKey] = created;
            }
            else if (existing.IsDeleted || !existing.IsDirectory)
            {
                existing.Path = dirEntry.RelativePath;
                existing.IsDirectory = true;
                existing.Size = 0;
                existing.Sha256 = null;
                existing.IsDeleted = false;
                existing.DeletedAtUtc = null;
                existing.Version++;
                existing.LastModifiedUtc = dirEntry.LastModifiedUtc;
                existing.UploadedAtUtc = now;
                existing.UploadedByDeviceId = deviceId;
                existing.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);
            }
        }

        // 4. Restore files
        int filesRestored = 0;
        foreach (var fileEntry in snapshot.Entries.Where(e => !e.IsDirectory))
        {
            existingByKey.TryGetValue(fileEntry.PathKey, out var existing);

            // Skip if active file already has identical content
            if (existing != null
                && !existing.IsDeleted
                && !existing.IsDirectory
                && !string.IsNullOrEmpty(fileEntry.Sha256)
                && string.Equals(existing.Sha256, fileEntry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sourceBlobKey = fileEntry.BlobRelativePath;
            if (string.IsNullOrEmpty(sourceBlobKey) && fileEntry.FileVersionId.HasValue)
            {
                sourceBlobKey = await _db.FileVersions.AsNoTracking()
                    .Where(v => v.Id == fileEntry.FileVersionId.Value)
                    .Select(v => v.BlobRelativePath)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (string.IsNullOrEmpty(sourceBlobKey))
            {
                _logger.LogWarning("Skipping snapshot restore of '{Path}': source blob key missing", fileEntry.RelativePath);
                continue;
            }

            if (existing == null)
            {
                var newFileId = Guid.NewGuid().ToString("N");
                var copiedBlob = await _blobStorage.CopyBlobAsync(username, newFileId, 1, sourceBlobKey, cancellationToken);
                if (copiedBlob == null)
                {
                    _logger.LogWarning("Skipping snapshot restore of '{Path}': source blob '{Blob}' missing in storage", fileEntry.RelativePath, sourceBlobKey);
                    continue;
                }

                var newFile = new FileRecord
                {
                    Id = newFileId,
                    UserId = userId,
                    Path = fileEntry.RelativePath,
                    PathKey = fileEntry.PathKey,
                    IsDirectory = false,
                    Size = fileEntry.Size,
                    Sha256 = fileEntry.Sha256,
                    Version = 1,
                    LastModifiedUtc = fileEntry.LastModifiedUtc,
                    UploadedAtUtc = now,
                    UploadedByDeviceId = deviceId,
                    IsDeleted = false,
                    DeletedAtUtc = null,
                    ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken)
                };
                _db.Files.Add(newFile);
                existingByKey[fileEntry.PathKey] = newFile;

                _db.FileVersions.Add(new FileVersionRecord
                {
                    FileId = newFileId,
                    Version = 1,
                    Sha256 = fileEntry.Sha256 ?? string.Empty,
                    Size = fileEntry.Size,
                    BlobRelativePath = copiedBlob,
                    CreatedUtc = now,
                    DeviceId = deviceId
                });
            }
            else
            {
                var newVersion = existing.Version + 1;
                var copiedBlob = await _blobStorage.CopyBlobAsync(username, existing.Id, newVersion, sourceBlobKey, cancellationToken);
                if (copiedBlob == null)
                {
                    _logger.LogWarning("Skipping snapshot restore of '{Path}': source blob '{Blob}' missing in storage", fileEntry.RelativePath, sourceBlobKey);
                    continue;
                }

                existing.Path = fileEntry.RelativePath;
                existing.IsDirectory = false;
                existing.Size = fileEntry.Size;
                existing.Sha256 = fileEntry.Sha256;
                existing.Version = newVersion;
                existing.LastModifiedUtc = fileEntry.LastModifiedUtc;
                existing.UploadedAtUtc = now;
                existing.UploadedByDeviceId = deviceId;
                existing.IsDeleted = false;
                existing.DeletedAtUtc = null;
                existing.ChangeSeq = await IncrementUserCounterAsync(userId, cancellationToken);

                _db.FileVersions.Add(new FileVersionRecord
                {
                    FileId = existing.Id,
                    Version = newVersion,
                    Sha256 = fileEntry.Sha256 ?? string.Empty,
                    Size = fileEntry.Size,
                    BlobRelativePath = copiedBlob,
                    CreatedUtc = now,
                    DeviceId = deviceId
                });
            }

            filesRestored++;
        }

        // 5. Destructive linear rollback: delete all newer snapshots
        int deletedSnapCount = newerSnapshots.Count;
        if (deletedSnapCount > 0)
        {
            _db.FolderSnapshots.RemoveRange(newerSnapshots);
        }

        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = now,
            UserId = userId,
            DeviceId = deviceId,
            Action = "SnapshotRestore",
            Path = snapshot.FolderPath,
            Result = "Success",
            Message = $"Restored snapshot '{snapshot.Name}' (#{snapshot.SequenceNumber}): {filesRestored} file(s) restored, {filesRemoved} removed, {deletedSnapCount} newer snapshot(s) deleted"
        });

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        // 6. Garbage-collect any blobs unpinned by deleting newer snapshots
        var freedBytes = await GarbageCollectUnpinnedVersionsAsync(candidateGcVersionIds, cancellationToken);

        return SnapshotOpResult<SnapshotRestoreResultDto>.Ok(new SnapshotRestoreResultDto(
            snapshot.Id,
            snapshot.FolderPath,
            filesRestored,
            filesRemoved,
            deletedSnapCount,
            freedBytes
        ));
    }

    public async Task<SnapshotOpResult<DeleteSnapshotsResultDto>> DeleteSnapshotAsync(
        int userId,
        string snapshotId,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        using var userWriteLock = await UserWriteLock.AcquireAsync(userId, cancellationToken);

        var snapshot = await _db.FolderSnapshots
            .Include(s => s.Entries)
            .FirstOrDefaultAsync(s => s.UserId == userId && s.Id == snapshotId, cancellationToken);

        if (snapshot == null)
        {
            return SnapshotOpResult<DeleteSnapshotsResultDto>.Fail(SnapshotOpStatus.NotFound, "Snapshot not found.");
        }

        var candidateVersionIds = snapshot.Entries
            .Where(e => e.FileVersionId != null)
            .Select(e => e.FileVersionId!.Value)
            .ToHashSet();

        var snapName = snapshot.Name;
        var folderPath = snapshot.FolderPath;

        _db.FolderSnapshots.Remove(snapshot);
        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = userId,
            DeviceId = deviceId,
            Action = "SnapshotDelete",
            Path = folderPath,
            Result = "Success",
            Message = $"Deleted snapshot '{snapName}'"
        });

        await _db.SaveChangesAsync(cancellationToken);

        var freedBytes = await GarbageCollectUnpinnedVersionsAsync(candidateVersionIds, cancellationToken);
        return SnapshotOpResult<DeleteSnapshotsResultDto>.Ok(new DeleteSnapshotsResultDto(1, freedBytes));
    }

    public async Task<SnapshotOpResult<DeleteSnapshotsResultDto>> DeleteAllSnapshotsAsync(
        int userId,
        string folderPath,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeTopLevelFolder(folderPath, out var normalizedFolder, out var folderKey, out var folderError))
        {
            return SnapshotOpResult<DeleteSnapshotsResultDto>.Fail(SnapshotOpStatus.BadRequest, folderError!);
        }

        using var userWriteLock = await UserWriteLock.AcquireAsync(userId, cancellationToken);

        var snapshots = await _db.FolderSnapshots
            .Include(s => s.Entries)
            .Where(s => s.UserId == userId && s.FolderPathKey == folderKey)
            .ToListAsync(cancellationToken);

        if (snapshots.Count == 0)
        {
            return SnapshotOpResult<DeleteSnapshotsResultDto>.Ok(new DeleteSnapshotsResultDto(0, 0));
        }

        var candidateVersionIds = snapshots
            .SelectMany(s => s.Entries)
            .Where(e => e.FileVersionId != null)
            .Select(e => e.FileVersionId!.Value)
            .ToHashSet();

        var count = snapshots.Count;
        var displayFolder = snapshots[0].FolderPath;

        _db.FolderSnapshots.RemoveRange(snapshots);
        _db.ActivityLogs.Add(new ActivityLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserId = userId,
            DeviceId = deviceId,
            Action = "SnapshotDelete",
            Path = displayFolder,
            Result = "Success",
            Message = $"Deleted all {count} snapshot(s) for '{displayFolder}'"
        });

        await _db.SaveChangesAsync(cancellationToken);

        var freedBytes = await GarbageCollectUnpinnedVersionsAsync(candidateVersionIds, cancellationToken);
        return SnapshotOpResult<DeleteSnapshotsResultDto>.Ok(new DeleteSnapshotsResultDto(count, freedBytes));
    }

    public async Task<(Stream? ZipStream, string? DownloadFileName, string? Error)> ExportSnapshotZipAsync(
        int userId,
        string snapshotId,
        string? deviceId,
        CancellationToken cancellationToken)
    {
        var snapshot = await _db.FolderSnapshots.AsNoTracking()
            .Include(s => s.Entries)
            .FirstOrDefaultAsync(s => s.UserId == userId && s.Id == snapshotId, cancellationToken);

        if (snapshot == null)
        {
            return (null, null, "Snapshot not found.");
        }

        var tempZipPath = Path.Combine(Path.GetTempPath(), $"foldersyncer-snap-{Guid.NewGuid():N}.zip");
        var fileStream = new FileStream(
            tempZipPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        try
        {
            var folderPrefix = snapshot.FolderPath.TrimEnd('/') + "/";
            int zippedFiles = 0;

            using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                // Add directories first (preserves empty directories)
                foreach (var dir in snapshot.Entries.Where(e => e.IsDirectory).OrderBy(e => e.RelativePath))
                {
                    var rel = StripPrefix(dir.RelativePath, folderPrefix);
                    if (!string.IsNullOrEmpty(rel))
                    {
                        archive.CreateEntry(rel.TrimEnd('/') + "/");
                    }
                }

                // Stream each file blob into the archive
                foreach (var file in snapshot.Entries.Where(e => !e.IsDirectory).OrderBy(e => e.RelativePath))
                {
                    var blobKey = file.BlobRelativePath;
                    if (string.IsNullOrEmpty(blobKey) && file.FileVersionId.HasValue)
                    {
                        blobKey = await _db.FileVersions.AsNoTracking()
                            .Where(v => v.Id == file.FileVersionId.Value)
                            .Select(v => v.BlobRelativePath)
                            .FirstOrDefaultAsync(cancellationToken);
                    }

                    if (string.IsNullOrEmpty(blobKey)) continue;

                    await using var readResult = await _blobStorage.OpenReadAsync(blobKey, cancellationToken);
                    if (readResult == null) continue;

                    var rel = StripPrefix(file.RelativePath, folderPrefix);
                    if (string.IsNullOrEmpty(rel)) continue;

                    var entry = archive.CreateEntry(rel, CompressionLevel.Fastest);
                    if (file.LastModifiedUtc.Year >= 1980)
                    {
                        entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(file.LastModifiedUtc, DateTimeKind.Utc));
                    }

                    await using var entryStream = entry.Open();
                    await readResult.Content.CopyToAsync(entryStream, cancellationToken);
                    zippedFiles++;
                }
            }

            fileStream.Position = 0;

            _db.ActivityLogs.Add(new ActivityLog
            {
                TimestampUtc = DateTime.UtcNow,
                UserId = userId,
                DeviceId = deviceId,
                Action = "SnapshotExport",
                Path = snapshot.FolderPath,
                Result = "Success",
                Message = $"Downloaded snapshot '{snapshot.Name}' as ZIP ({zippedFiles} file(s))"
            });
            await _db.SaveChangesAsync(cancellationToken);

            var safeFolder = SanitizeFileName(snapshot.FolderPath);
            var safeName = SanitizeFileName(snapshot.Name);
            return (fileStream, $"{safeFolder}-{safeName}.zip", null);
        }
        catch
        {
            await fileStream.DisposeAsync();
            throw;
        }
    }

    private async Task<HashSet<int>> GetActiveLiveVersionIdsAsync(int userId, CancellationToken cancellationToken)
    {
        var activeFiles = await _db.Files.AsNoTracking()
            .Where(f => f.UserId == userId && !f.IsDeleted && !f.IsDirectory)
            .Select(f => new { f.Id, f.Version })
            .ToListAsync(cancellationToken);

        if (activeFiles.Count == 0)
        {
            return new HashSet<int>();
        }

        var fileIds = activeFiles.Select(f => f.Id).ToList();
        var activeVersionMap = activeFiles.ToDictionary(f => f.Id, f => f.Version, StringComparer.Ordinal);

        var versions = await _db.FileVersions.AsNoTracking()
            .Where(v => fileIds.Contains(v.FileId))
            .Select(v => new { v.Id, v.FileId, v.Version })
            .ToListAsync(cancellationToken);

        var result = new HashSet<int>();
        foreach (var v in versions)
        {
            if (activeVersionMap.TryGetValue(v.FileId, out var curVer) && curVer == v.Version)
            {
                result.Add(v.Id);
            }
        }
        return result;
    }

    private async Task<long> GarbageCollectUnpinnedVersionsAsync(
        HashSet<int> candidateVersionIds,
        CancellationToken cancellationToken)
    {
        if (candidateVersionIds.Count == 0)
        {
            return 0;
        }

        // Exclude any version still pinned by another snapshot
        var stillPinned = (await _db.FolderSnapshotEntries.AsNoTracking()
            .Where(e => e.FileVersionId != null && candidateVersionIds.Contains(e.FileVersionId.Value))
            .Select(e => e.FileVersionId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var unpinnedIds = candidateVersionIds.Where(id => !stillPinned.Contains(id)).ToList();
        if (unpinnedIds.Count == 0)
        {
            return 0;
        }

        var candidateVersions = await _db.FileVersions
            .Where(v => unpinnedIds.Contains(v.Id))
            .ToListAsync(cancellationToken);

        if (candidateVersions.Count == 0)
        {
            return 0;
        }

        var retentionCount = _config.GetValue<int>("Storage:VersionRetentionCount", 5);
        var affectedFileIds = candidateVersions.Select(v => v.FileId).Distinct().ToList();

        var existingFiles = await _db.Files.AsNoTracking()
            .Where(f => affectedFileIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, StringComparer.Ordinal, cancellationToken);

        var allVersionsForFiles = await _db.FileVersions.AsNoTracking()
            .Where(v => affectedFileIds.Contains(v.FileId))
            .GroupBy(v => v.FileId)
            .ToDictionaryAsync(
                g => g.Key,
                g => g.OrderByDescending(v => v.Version).Select(v => v.Id).ToList(),
                StringComparer.Ordinal,
                cancellationToken);

        var toDelete = new List<FileVersionRecord>();
        foreach (var ver in candidateVersions)
        {
            if (!existingFiles.TryGetValue(ver.FileId, out var fileRecord))
            {
                // Parent file was permanently purged from Trash — safe to remove
                toDelete.Add(ver);
                continue;
            }

            // Never delete the currently active version
            if (!fileRecord.IsDeleted && fileRecord.Version == ver.Version)
            {
                continue;
            }

            // Keep within VersionRetentionCount
            if (allVersionsForFiles.TryGetValue(ver.FileId, out var orderedIds))
            {
                var rank = orderedIds.IndexOf(ver.Id);
                if (rank >= 0 && rank < retentionCount)
                {
                    continue;
                }
            }

            toDelete.Add(ver);
        }

        if (toDelete.Count == 0)
        {
            return 0;
        }

        long freedBytes = toDelete.Sum(v => v.Size);
        _db.FileVersions.RemoveRange(toDelete);
        await _db.SaveChangesAsync(cancellationToken);

        foreach (var ver in toDelete)
        {
            await _blobStorage.DeleteBlobAsync(ver.BlobRelativePath, cancellationToken);
        }

        return freedBytes;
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

    public static bool TryNormalizeTopLevelFolder(
        string? rawFolderPath,
        out string normalized,
        out string folderKey,
        out string? error)
    {
        normalized = string.Empty;
        folderKey = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawFolderPath))
        {
            error = "Folder path is required.";
            return false;
        }

        var trimmed = rawFolderPath.Trim().Trim('/');
        if (!PathRules.TryValidatePath(trimmed, out normalized, out var pathError))
        {
            error = pathError ?? "Invalid folder path.";
            return false;
        }

        if (normalized.Contains('/'))
        {
            error = "Snapshots can only be created on top-level folders.";
            return false;
        }

        folderKey = PathRules.ToLookupKey(normalized);
        return true;
    }

    public static bool TryValidateSnapshotName(string? rawName, out string cleanName, out string? error)
    {
        cleanName = (rawName ?? string.Empty).Trim();
        error = null;

        if (string.IsNullOrWhiteSpace(cleanName))
        {
            error = "Snapshot name is required.";
            return false;
        }

        if (cleanName.Length > MaxSnapshotNameLength)
        {
            error = $"Snapshot name must be {MaxSnapshotNameLength} characters or fewer.";
            return false;
        }

        return true;
    }

    private static string StripPrefix(string path, string prefix)
    {
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return path[prefix.Length..];
        }
        return path;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
        var result = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(result) ? "snapshot" : result;
    }
}
