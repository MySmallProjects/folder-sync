using FolderSyncEr.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace FolderSyncEr.Server.Services;

public record UserStorageBreakdown(
    long ActiveUsedSpace,
    long SnapshotsUsedSpace,
    long OtherUsedSpace,
    long TotalUsedSpace,
    long? UserQuotaBytes,
    long? EffectiveQuotaBytes,
    long TrashUsedSpace = 0,
    long VersionHistoryUsedSpace = 0
);

/// <summary>
/// Computes accurate per-user storage breakdown (active files, snapshot-only pinned blobs,
/// version history blobs, and soft-deleted trash blobs) without double-counting shared blobs.
/// </summary>
public static class StorageUsageCalculator
{
    public static async Task<UserStorageBreakdown> CalculateAsync(
        ServerDbContext db,
        IConfiguration config,
        int userId,
        CancellationToken cancellationToken)
    {
        var userQuota = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.QuotaBytes)
            .FirstOrDefaultAsync(cancellationToken);

        var defaultQuota = config.GetValue<long?>("Storage:UserQuotaBytes", null);
        var effectiveQuota = userQuota ?? defaultQuota;

        // 1. All files belonging to this user (active + soft-deleted)
        var userFiles = await db.Files.AsNoTracking()
            .Where(f => f.UserId == userId && !f.IsDirectory)
            .Select(f => new { f.Id, f.Version, f.IsDeleted })
            .ToListAsync(cancellationToken);

        var userFileIds = userFiles.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var deletedFileIds = userFiles.Where(f => f.IsDeleted).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var activeFileCurrentVersion = userFiles
            .Where(f => !f.IsDeleted)
            .ToDictionary(f => f.Id, f => f.Version, StringComparer.Ordinal);

        // 2. All FileVersionIds pinned by any snapshot of this user
        var pinnedVersionIds = (await db.FolderSnapshotEntries.AsNoTracking()
            .Where(e => e.FileVersionId != null && e.Snapshot!.UserId == userId)
            .Select(e => e.FileVersionId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken))
            .ToHashSet();

        if (userFileIds.Count == 0 && pinnedVersionIds.Count == 0)
        {
            return new UserStorageBreakdown(0, 0, 0, 0, userQuota, effectiveQuota, 0, 0);
        }

        // 3. Load all FileVersions relevant to this user (owned by user's files OR pinned by user's snapshots)
        var versions = await db.FileVersions.AsNoTracking()
            .Where(v => userFileIds.Contains(v.FileId) || pinnedVersionIds.Contains(v.Id))
            .Select(v => new { v.Id, v.FileId, v.Version, v.Size })
            .ToListAsync(cancellationToken);

        long activeBytes = 0;
        long snapshotOnlyBytes = 0;
        long trashBytes = 0;
        long historyBytes = 0;

        foreach (var v in versions)
        {
            var isActiveCurrent = activeFileCurrentVersion.TryGetValue(v.FileId, out var curVer) && curVer == v.Version;
            if (isActiveCurrent)
            {
                activeBytes += v.Size;
            }
            else if (pinnedVersionIds.Contains(v.Id))
            {
                snapshotOnlyBytes += v.Size;
            }
            else if (deletedFileIds.Contains(v.FileId))
            {
                trashBytes += v.Size;
            }
            else
            {
                historyBytes += v.Size;
            }
        }

        var otherBytes = trashBytes + historyBytes;
        var totalBytes = activeBytes + snapshotOnlyBytes + otherBytes;
        return new UserStorageBreakdown(
            activeBytes,
            snapshotOnlyBytes,
            otherBytes,
            totalBytes,
            userQuota,
            effectiveQuota,
            trashBytes,
            historyBytes);
    }
}
