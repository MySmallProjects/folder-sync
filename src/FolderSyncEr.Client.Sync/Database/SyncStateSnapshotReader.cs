using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Oire.SharpSync.Core;
using Oire.SharpSync.Database;

namespace FolderSyncEr.Client.Sync.Database;

/// <summary>
/// Reads the last known sync state rows from a local folder's .foldersyncer/sharpsync.db
/// without requiring an active SyncCoordinator (e.g., when an account is disabled, paused, or offline).
/// </summary>
public static class SyncStateSnapshotReader
{
    public static async Task<IReadOnlyList<SyncState>> ReadFromFolderAsync(
        string? syncFolderPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(syncFolderPath))
        {
            return Array.Empty<SyncState>();
        }

        var dbPath = Path.Combine(syncFolderPath, ".foldersyncer", "sharpsync.db");
        if (!File.Exists(dbPath))
        {
            return Array.Empty<SyncState>();
        }

        try
        {
            using var db = new SqliteSyncDatabase(dbPath);
            await db.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var states = await db.GetAllSyncStatesAsync(cancellationToken).ConfigureAwait(false);
            return states.ToList();
        }
        catch
        {
            return Array.Empty<SyncState>();
        }
    }
}
