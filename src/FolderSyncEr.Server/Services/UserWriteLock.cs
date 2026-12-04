using System.Collections.Concurrent;

namespace FolderSyncEr.Server.Services;

/// <summary>
/// Shared per-user write lock serializing FileService, TrashService, and SnapshotService mutations
/// so concurrent operations do not race on UserCounters or Files in SQLite.
/// </summary>
public static class UserWriteLock
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();

    public static async Task<IDisposable> AcquireAsync(int userId, CancellationToken cancellationToken)
    {
        var sem = _locks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(cancellationToken);
        return new SemaphoreReleaser(sem);
    }

    private sealed class SemaphoreReleaser(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
