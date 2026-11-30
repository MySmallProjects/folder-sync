using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FolderSyncEr.Client.Sync.Registry;
using FolderSyncEr.Client.Sync.Storage;
using FolderSyncEr.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oire.SharpSync.Core;
using Oire.SharpSync.Database;

namespace FolderSyncEr.Client.Sync.Database;

/// <summary>
/// Decorates ISyncDatabase with:
/// 1. Suppression of incorrect 'Synced' status for failed/conflicted files (Mitigating Risk R1).
/// 2. Version tagging in SyncState.ETag for UI display without extra databases.
/// </summary>
public sealed class GuardedSyncDatabase : ISyncDatabase
{
    private readonly ISyncDatabase _inner;
    private readonly RunFailureRegistry _failureRegistry;
    private readonly RemoteSnapshot _snapshot;
    private readonly ILogger<GuardedSyncDatabase> _logger;
    private readonly SemaphoreSlim _dbLock = new(1, 1);

    public GuardedSyncDatabase(
        ISyncDatabase inner,
        RunFailureRegistry failureRegistry,
        RemoteSnapshot snapshot,
        ILogger<GuardedSyncDatabase>? logger = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _failureRegistry = failureRegistry ?? throw new ArgumentNullException(nameof(failureRegistry));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _logger = logger ?? NullLogger<GuardedSyncDatabase>.Instance;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        return _inner.InitializeAsync(cancellationToken);
    }

    public async Task<SyncState?> GetSyncStateAsync(string path, CancellationToken cancellationToken = default)
    {
        await _dbLock.WaitAsync(cancellationToken);
        try
        {
            return await _inner.GetSyncStateAsync(path, cancellationToken);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task UpdateSyncStateAsync(SyncState state, CancellationToken cancellationToken = default)
    {
        if (state == null) return;

        await _dbLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await _inner.GetSyncStateAsync(state.Path, cancellationToken);

            // Prevent UNIQUE constraint failed: SyncStates.Path when SharpSync attempts to insert
            // a state row for a path that already exists (e.g., concurrent first-time creation conflict).
            if (existing != null && state.Id == 0)
            {
                state.Id = existing.Id;
            }

            // Mitigate R1: Check if this file failed during the current run
            var hasFailure = _failureRegistry.TryGetFailure(state.Path, out var failure) && failure != null;
            if (hasFailure || state.Status == SyncStatus.Error)
            {
                if (hasFailure && state.Status == SyncStatus.Synced)
                {
                    _logger.LogWarning("Prevented marking '{Path}' as Synced due to recorded failure: {Error}", state.Path, failure!.Message);
                }

                state.Status = SyncStatus.Error;
                if (failure != null)
                {
                    state.ErrorMessage = failure.Message;
                }

                // Preserve the last known good Synced baseline so the next sync retries the local change
                // instead of treating the failed upload's hash/mtime as already synced.
                if (existing != null && existing.Status == SyncStatus.Synced)
                {
                    state.LocalHash = existing.LocalHash;
                    state.RemoteHash = existing.RemoteHash;
                    state.LocalModified = existing.LocalModified;
                    state.RemoteModified = existing.RemoteModified;
                    state.LocalSize = existing.LocalSize;
                    state.RemoteSize = existing.RemoteSize;
                    state.ETag = existing.ETag;
                }
                else if (existing == null)
                {
                    state.ETag = null;
                }
            }
            else if (state.Status == SyncStatus.Synced)
            {
                // Stamp server version into ETag column for UI display
                if (_snapshot.TryGetFileDto(state.Path, out var dto) && dto != null)
                {
                    state.ETag = dto.Version.ToString();
                }
                else if (_snapshot.GetItem(state.Path) == null &&
                         string.IsNullOrEmpty(state.LocalHash) &&
                         string.IsNullOrEmpty(state.RemoteHash))
                {
                    // Completed deletion: remove the state entry so a later server-side restore
                    // is detected as a new remote item and downloaded rather than re-deleted.
                    await _inner.DeleteSyncStateAsync(state.Path, cancellationToken);
                    return;
                }
            }

            try
            {
                await _inner.UpdateSyncStateAsync(state, cancellationToken);
            }
            catch (Exception ex) when (ex.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
            {
                // Fallback if inner SqliteSyncDatabase attempted INSERT instead of UPDATE on an existing Path
                _logger.LogDebug(ex, "Replacing existing SyncState row for '{Path}' after UNIQUE constraint conflict.", state.Path);
                await _inner.DeleteSyncStateAsync(state.Path, cancellationToken);
                state.Id = 0;
                await _inner.UpdateSyncStateAsync(state, cancellationToken);
            }
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task DeleteSyncStateAsync(string path, CancellationToken cancellationToken = default)
    {
        await _dbLock.WaitAsync(cancellationToken);
        try
        {
            await _inner.DeleteSyncStateAsync(path, cancellationToken);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public Task<IEnumerable<SyncState>> GetAllSyncStatesAsync(CancellationToken cancellationToken = default)
    {
        return _inner.GetAllSyncStatesAsync(cancellationToken);
    }

    public Task<IEnumerable<SyncState>> GetSyncStatesByPrefixAsync(string pathPrefix, CancellationToken cancellationToken = default)
    {
        return _inner.GetSyncStatesByPrefixAsync(pathPrefix, cancellationToken);
    }

    public Task<IEnumerable<SyncState>> GetPendingSyncStatesAsync(CancellationToken cancellationToken = default)
    {
        return _inner.GetPendingSyncStatesAsync(cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        return _inner.ClearAsync(cancellationToken);
    }

    public Task<DatabaseStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        return _inner.GetStatsAsync(cancellationToken);
    }

    public Task LogOperationAsync(
        string path,
        SyncActionType actionType,
        bool isDirectory,
        long size,
        ChangeSource source,
        DateTime startedAt,
        DateTime completedAt,
        bool success,
        string? errorMessage = null,
        string? renamedFrom = null,
        string? renamedTo = null,
        CancellationToken cancellationToken = default)
    {
        return _inner.LogOperationAsync(
            path, actionType, isDirectory, size, source, startedAt, completedAt, success, errorMessage, renamedFrom, renamedTo, cancellationToken);
    }

    public Task<IReadOnlyList<CompletedOperation>> GetRecentOperationsAsync(int limit, DateTime? since = null, CancellationToken cancellationToken = default)
    {
        return _inner.GetRecentOperationsAsync(limit, since, cancellationToken);
    }

    public Task<int> ClearOperationHistoryAsync(DateTime olderThan, CancellationToken cancellationToken = default)
    {
        return _inner.ClearOperationHistoryAsync(olderThan, cancellationToken);
    }

    public void Dispose()
    {
        _inner.Dispose();
    }
}
