using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Common;
using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Client.Sync.Database;
using FolderSyncEr.Client.Sync.Registry;
using FolderSyncEr.Client.Sync.Storage;
using FolderSyncEr.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oire.SharpSync.Core;
using Oire.SharpSync.Database;
using Oire.SharpSync.Storage;
using Oire.SharpSync.Sync;

namespace FolderSyncEr.Client.Sync.Coordinator;

public record ClientSyncResult(
    bool Success,
    int ItemsProcessed,
    int ConflictsResolved,
    int ErrorsCount,
    TimeSpan Duration,
    string? ErrorMessage,
    SyncRunDetails? Details = null
);

public sealed class CoordinatorProgressEventArgs : EventArgs
{
    public int ProcessedItems { get; init; }
    public int TotalItems { get; init; }
    public string CurrentItem { get; init; } = string.Empty;
    public double Percentage { get; init; }
}

public sealed class CoordinatorSyncCompletedEventArgs : EventArgs
{
    public ClientSyncResult Result { get; init; } = null!;
}

/// <summary>
/// Top-level coordinator managing the synchronization lifecycle between the local folder,
/// the SharpSync engine, and the remote REST storage service.
/// </summary>
public sealed class SyncCoordinator : IDisposable
{
    private readonly IFileSyncApi _api;
    private readonly string _localFolderPath;
    private readonly string _deviceId;
    private readonly IConflictPromptHandler? _promptHandler;
    private readonly ILogger<SyncCoordinator> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IClientActivityService? _activityService;

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly RunFailureRegistry _failureRegistry = new();

    private SafeLocalStorage? _localStorage;
    private RestRemoteStorage? _remoteStorage;
    private GuardedSyncDatabase? _guardedDb;
    private PolicyConflictResolver? _conflictResolver;
    private SyncEngine? _engine;
    private RemoteSnapshot? _currentSnapshot;

    private readonly object _debounceLock = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private Timer? _periodicTimer;
    private TimeSpan _periodicInterval = TimeSpan.FromMinutes(5);
    private DateTime? _firstChangeTimeUtc;
    private TimeSpan _cooldownDuration = TimeSpan.FromSeconds(30);
    private TimeSpan _maxWaitDuration = TimeSpan.FromSeconds(300);
    private bool _pendingSyncRequested;
    private bool _dbInitialized;
    private bool _isDisposed;

    public string LocalFolderPath => _localFolderPath;
    public bool IsSynchronizing { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsServerUnreachable { get; private set; }
    public DateTime? LastSyncTimeUtc { get; private set; }
    public string? LastError { get; private set; }
    public BackoffRetryPolicy BackoffPolicy { get; }

    public TimeSpan CooldownDuration
    {
        get => _cooldownDuration;
        set => _cooldownDuration = value > TimeSpan.Zero ? value : TimeSpan.FromSeconds(1);
    }

    public TimeSpan MaxWaitDuration
    {
        get => _maxWaitDuration;
        set => _maxWaitDuration = value >= _cooldownDuration ? value : _cooldownDuration;
    }

    public ConflictPolicy Policy
    {
        get => _conflictResolver?.Policy ?? ConflictPolicy.KeepBoth;
        set
        {
            if (_conflictResolver != null)
                _conflictResolver.Policy = value;
        }
    }

    public event EventHandler<CoordinatorProgressEventArgs>? ProgressChanged;
    public event EventHandler<StorageProgressEventArgs>? FileProgressChanged;
    public event EventHandler<FileConflictEventArgs>? ConflictDetected;
    public event EventHandler<CoordinatorSyncCompletedEventArgs>? SyncCompleted;

    public SyncCoordinator(
        IFileSyncApi api,
        string localFolderPath,
        string deviceId,
        ConflictPolicy policy = ConflictPolicy.KeepBoth,
        IConflictPromptHandler? promptHandler = null,
        ILoggerFactory? loggerFactory = null,
        BackoffRetryPolicy? backoffPolicy = null,
        IClientActivityService? activityService = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _localFolderPath = Path.GetFullPath(localFolderPath ?? throw new ArgumentNullException(nameof(localFolderPath)));
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? Environment.MachineName : deviceId;
        _promptHandler = promptHandler;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<SyncCoordinator>();
        BackoffPolicy = backoffPolicy ?? new BackoffRetryPolicy();
        _activityService = activityService;

        InitializeEngine(policy);
    }

    private void InitializeEngine(ConflictPolicy policy)
    {
        var metaDir = Path.Combine(_localFolderPath, ".foldersyncer");
        if (!Directory.Exists(metaDir))
        {
            Directory.CreateDirectory(metaDir);
        }

        var dbPath = Path.Combine(metaDir, "sharpsync.db");
        var rawDb = new SqliteSyncDatabase(dbPath);

        _currentSnapshot = new RemoteSnapshot();
        _guardedDb = new GuardedSyncDatabase(rawDb, _failureRegistry, _currentSnapshot, _loggerFactory.CreateLogger<GuardedSyncDatabase>());
        _localStorage = new SafeLocalStorage(_localFolderPath, _loggerFactory.CreateLogger<SafeLocalStorage>(), _failureRegistry);
        _remoteStorage = new RestRemoteStorage(
            _api,
            _currentSnapshot,
            _failureRegistry,
            path =>
            {
                var fullPath = Path.Combine(_localFolderPath, path.Replace('/', Path.DirectorySeparatorChar));
                return File.Exists(fullPath) ? File.GetLastWriteTimeUtc(fullPath) : null;
            },
            _loggerFactory.CreateLogger<RestRemoteStorage>());
        _conflictResolver = new PolicyConflictResolver(_localFolderPath, _deviceId, policy, _promptHandler, _loggerFactory.CreateLogger<PolicyConflictResolver>());

        var filter = new SyncFilter();
        filter.AddExclusionPattern(".foldersyncer/**");
        filter.AddExclusionPattern(".foldersyncer");
        filter.AddExclusionPattern("* (conflict *");
        filter.AddExclusionPattern("~*");
        filter.AddExclusionPattern("*.tmp");
        filter.AddExclusionPattern("*.swp");
        filter.AddExclusionPattern("*.crswap");
        filter.AddExclusionPattern(".#*");

        var engineLogger = _loggerFactory.CreateLogger<SyncEngine>();

        _engine = new SyncEngine(
            localStorage: _localStorage,
            remoteStorage: _remoteStorage,
            database: _guardedDb,
            conflictResolver: _conflictResolver,
            filter: filter,
            logger: engineLogger,
            maxParallelism: 4,
            useChecksums: true,
            changeDetectionWindow: TimeSpan.FromSeconds(2));

        _engine.ProgressChanged += (s, e) =>
        {
            ProgressChanged?.Invoke(this, new CoordinatorProgressEventArgs
            {
                ProcessedItems = e.Progress.ProcessedItems,
                TotalItems = e.Progress.TotalItems,
                CurrentItem = e.CurrentItem ?? string.Empty,
                Percentage = e.Progress.Percentage
            });
        };

        _conflictResolver.ConflictResolved += (s, details) =>
        {
            _activityService?.LogActivity(
                $"Conflict on {details.Path} — {details.ResolutionAction}",
                "Conflict",
                conflictDetails: details);
        };

        _engine.ConflictDetected += (s, e) =>
        {
            ConflictDetected?.Invoke(this, e);
        };

        _localStorage.ProgressChanged += (s, e) => FileProgressChanged?.Invoke(this, e);
        _remoteStorage.ProgressChanged += (s, e) => FileProgressChanged?.Invoke(this, e);
    }

    public async Task<ClientSyncResult> RunSyncAsync(CancellationToken cancellationToken = default)
    {
        if (_isDisposed)
            throw new ObjectDisposedException(nameof(SyncCoordinator));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var ct = linkedCts.Token;

        // Serialize execution: single-flight with pending queue (Mitigating Risk R13)
        if (!await _syncLock.WaitAsync(0, ct))
        {
            _logger.LogDebug("Sync already in progress; queuing follow-up sync.");
            _pendingSyncRequested = true;
            return new ClientSyncResult(false, 0, 0, 0, TimeSpan.Zero, "Sync already in progress.");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        IsSynchronizing = true;
        _failureRegistry.Clear();

        try
        {
            ClientSyncResult? lastResult = null;
            var dbRecoveryAttempted = false;
            do
            {
                if (_isDisposed || ct.IsCancellationRequested)
                    break;

                _pendingSyncRequested = false;

                try
                {
                    // 0. Ensure database initialized (and recover if DB file was deleted/unlinked while open)
                    var dbPath = GetSyncDatabasePath();
                    if (_dbInitialized && !File.Exists(dbPath))
                    {
                        dbRecoveryAttempted = true;
                        var (recovered, recoveryError) = await TryRecoverLocalDatabaseAsync(
                            $"Local sync database '{dbPath}' was missing or deleted while open.", ct);
                        if (!recovered)
                        {
                            throw new IOException($"Local sync database recovery failed: {recoveryError}");
                        }
                    }

                    if (!_dbInitialized)
                    {
                        await _guardedDb!.InitializeAsync(ct);
                        _dbInitialized = true;
                    }

                    // 1. Preflight check: verify API connection and DB reachability
                    var status = await _api.CheckConnectionAsync(ct);
                    if (!status.IsConnected)
                    {
                        IsServerUnreachable = true;
                        var msg = $"Server unreachable: {status.ErrorMessage ?? status.Status}";
                        _logger.LogWarning("Preflight failed: {Error}", msg);
                        LastError = msg;
                        var delay = BackoffPolicy.RecordFailure();
                        _logger.LogInformation("Applying truncated exponential backoff: next attempt in {DelaySeconds}s (attempt #{Attempt})",
                            delay.TotalSeconds, BackoffPolicy.ConsecutiveFailures);
                        try
                        {
                            _periodicTimer?.Change(delay, delay);
                        }
                        catch (ObjectDisposedException) { }

                        var unreachableResult = new ClientSyncResult(false, 0, 0, 1, sw.Elapsed, msg);
                        _activityService?.LogActivity("Sync failed: Server unreachable", "Sync");
                        SyncCompleted?.Invoke(this, new CoordinatorSyncCompletedEventArgs { Result = unreachableResult });
                        return unreachableResult;
                    }

                    IsServerUnreachable = false;

                    if (BackoffPolicy.IsInBackoff)
                    {
                        BackoffPolicy.Reset();
                        try
                        {
                            _periodicTimer?.Change(_periodicInterval, _periodicInterval);
                        }
                        catch (ObjectDisposedException) { }
                    }

                    // 2. Fetch fresh remote snapshot (Mitigating Risk R2)
                    var remoteFiles = await _api.ListFilesAsync(includeDeleted: false, limit: 10000, ct: ct);
                    _currentSnapshot!.Load(remoteFiles.Items, remoteFiles.SnapshotSeq, remoteFiles.ServerTimeUtc);

                    // 3. Pre-sync seeding pass (Mitigating Risk R8: both-new untracked files)
                    await ExecuteSeedingPassAsync(ct);

                    // 4. Run SharpSync engine
                    var options = new SyncOptions
                    {
                        ChecksumOnly = false,
                        ConflictResolution = ConflictResolution.Ask, // Passes control to IConflictResolver
                        DeleteExtraneous = false,
                        UpdateExisting = true,
                        PreserveTimestamps = true,
                        PreservePermissions = false,
                        Verbose = true
                    };

                    // Temporarily pause watcher so sync engine downloads don't trigger self-loop sync events
                    if (_watcher != null)
                    {
                        _watcher.EnableRaisingEvents = false;
                    }

                    var uploaded = new System.Collections.Concurrent.ConcurrentBag<string>();
                    var downloaded = new System.Collections.Concurrent.ConcurrentBag<string>();
                    var conflicted = new System.Collections.Concurrent.ConcurrentBag<string>();
                    var evaluated = new System.Collections.Concurrent.ConcurrentBag<string>();

                    void OnUpload(object? s, string p) => uploaded.Add(p.Replace('\\', '/'));
                    void OnDownload(object? s, string p) => downloaded.Add(p.Replace('\\', '/'));
                    void OnConflict(object? s, FileConflictEventArgs e) => conflicted.Add(e.Path.Replace('\\', '/'));
                    void OnProgress(object? s, CoordinatorProgressEventArgs e)
                    {
                        if (!string.IsNullOrWhiteSpace(e.CurrentItem))
                        {
                            evaluated.Add(e.CurrentItem.Replace('\\', '/'));
                        }
                    }

                    if (_remoteStorage != null) _remoteStorage.FileSynced += OnUpload;
                    if (_localStorage != null) _localStorage.FileSynced += OnDownload;
                    ConflictDetected += OnConflict;
                    ProgressChanged += OnProgress;

                    SyncResult syncResult;
                    try
                    {
                        syncResult = await _engine!.SynchronizeAsync(options, ct);
                    }
                    finally
                    {
                        if (_remoteStorage != null) _remoteStorage.FileSynced -= OnUpload;
                        if (_localStorage != null) _localStorage.FileSynced -= OnDownload;
                        ConflictDetected -= OnConflict;
                        ProgressChanged -= OnProgress;

                        if (_watcher != null && !_isDisposed)
                        {
                            _watcher.EnableRaisingEvents = true;
                        }
                    }

                    // If SharpSync returned a SQLite readonly error, attempt automatic recovery once and retry
                    if (!syncResult.Success && !dbRecoveryAttempted && IsReadonlyDatabaseError(syncResult.Error))
                    {
                        dbRecoveryAttempted = true;
                        var (recovered, _) = await TryRecoverLocalDatabaseAsync(syncResult.Error!.Message, ct);
                        if (recovered)
                        {
                            _failureRegistry.Clear();
                            _pendingSyncRequested = true;
                            continue;
                        }
                    }

                    LastSyncTimeUtc = DateTime.UtcNow;
                    LastError = null;

                    bool IsFile(string rel)
                    {
                        if (string.IsNullOrWhiteSpace(rel)) return false;
                        var norm = RemoteSnapshot.NormalizePath(rel);
                        var fullLocal = Path.Combine(_localFolderPath, norm.Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(fullLocal))
                            return false;

                        if (_currentSnapshot != null)
                        {
                            var item = _currentSnapshot.GetItem(norm);
                            if (item != null && item.IsDirectory)
                                return false;
                        }

                        return true;
                    }

                    var upList = uploaded.Where(IsFile).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
                    var downList = downloaded.Where(IsFile).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
                    var confList = conflicted.Where(IsFile).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

                    var allFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        var di = new DirectoryInfo(_localFolderPath);
                        if (di.Exists)
                        {
                            foreach (var fi in di.EnumerateFiles("*", SearchOption.AllDirectories))
                            {
                                var rel = Path.GetRelativePath(_localFolderPath, fi.FullName).Replace('\\', '/');
                                if (!rel.StartsWith(".foldersyncer", StringComparison.OrdinalIgnoreCase) &&
                                    !rel.StartsWith("~") && !rel.EndsWith(".tmp") && !rel.EndsWith(".swp") && !rel.EndsWith(".crswap"))
                                {
                                    allFiles.Add(rel);
                                }
                            }
                        }
                    }
                    catch { }

                    if (_currentSnapshot != null)
                    {
                        foreach (var remote in _currentSnapshot.GetAllItems())
                        {
                            if (!remote.IsDeleted && !remote.IsDirectory)
                            {
                                var rel = RemoteSnapshot.NormalizePath(remote.Path);
                                if (!rel.StartsWith(".foldersyncer", StringComparison.OrdinalIgnoreCase) &&
                                    !rel.StartsWith("~") && !rel.EndsWith(".tmp") && !rel.EndsWith(".swp") && !rel.EndsWith(".crswap"))
                                {
                                    allFiles.Add(rel);
                                }
                            }
                        }
                    }

                    foreach (var p in evaluated)
                    {
                        if (IsFile(p))
                        {
                            var norm = RemoteSnapshot.NormalizePath(p);
                            if (!norm.StartsWith(".foldersyncer", StringComparison.OrdinalIgnoreCase) &&
                                !norm.StartsWith("~") && !norm.EndsWith(".tmp") && !norm.EndsWith(".swp") && !norm.EndsWith(".crswap"))
                            {
                                allFiles.Add(norm);
                            }
                        }
                    }

                    var verifiedList = allFiles
                        .Where(IsFile)
                        .Where(f => !upList.Contains(f, StringComparer.OrdinalIgnoreCase) &&
                                    !downList.Contains(f, StringComparer.OrdinalIgnoreCase) &&
                                    !confList.Contains(f, StringComparer.OrdinalIgnoreCase))
                        .OrderBy(x => x)
                        .ToList();

                    var syncSuccess = syncResult.Success && _failureRegistry.GetAllFailures().Count == 0;
                    var syncErrMsg = syncResult.Error?.Message ?? _failureRegistry.GetAllFailures().FirstOrDefault().Value?.Message;

                    var details = new SyncRunDetails
                    {
                        TimestampUtc = DateTime.UtcNow,
                        DurationSeconds = sw.Elapsed.TotalSeconds,
                        Success = syncSuccess,
                        ErrorMessage = syncErrMsg,
                        UploadedFiles = upList,
                        DownloadedFiles = downList,
                        ConflictedFiles = confList,
                        VerifiedFiles = verifiedList
                    };

                    lastResult = new ClientSyncResult(
                        Success: syncSuccess,
                        ItemsProcessed: details.TotalItemsProcessed > 0 ? details.TotalItemsProcessed : (int)syncResult.TotalFilesProcessed,
                        ConflictsResolved: (int)syncResult.FilesConflicted,
                        ErrorsCount: _failureRegistry.GetAllFailures().Count + (syncResult.Error != null ? 1 : 0),
                        Duration: sw.Elapsed,
                        ErrorMessage: syncErrMsg,
                        Details: details
                    );

                    if (lastResult.Success)
                    {
                        if (lastResult.ItemsProcessed > 0 || upList.Count > 0 || downList.Count > 0)
                        {
                            var total = details.TotalItemsProcessed > 0 ? details.TotalItemsProcessed : lastResult.ItemsProcessed;
                            var itemText = total == 1 ? "1 item" : $"{total} items";
                            _activityService?.LogActivity($"Sync successful ({itemText})", "Sync", syncDetails: details);
                        }
                    }
                    else
                    {
                        var err = !string.IsNullOrWhiteSpace(lastResult.ErrorMessage) ? $": {lastResult.ErrorMessage}" : string.Empty;
                        _activityService?.LogActivity($"Sync failed{err}", "Sync", syncDetails: details);
                    }

                    SyncCompleted?.Invoke(this, new CoordinatorSyncCompletedEventArgs { Result = lastResult });
                }
                catch (Exception ex) when (!dbRecoveryAttempted && !_isDisposed && !ct.IsCancellationRequested && IsReadonlyDatabaseError(ex))
                {
                    dbRecoveryAttempted = true;
                    var (recovered, recoveryError) = await TryRecoverLocalDatabaseAsync(ex.Message, ct);
                    if (recovered)
                    {
                        _failureRegistry.Clear();
                        _pendingSyncRequested = true;
                        continue;
                    }

                    throw new IOException($"{ex.Message} (auto-recovery failed: {recoveryError})", ex);
                }

            } while (_pendingSyncRequested && !_isDisposed && !ct.IsCancellationRequested);

            return lastResult ?? new ClientSyncResult(true, 0, 0, 0, sw.Elapsed, null);
        }
        catch (OperationCanceledException) when (_isDisposed || cancellationToken.IsCancellationRequested)
        {
            return new ClientSyncResult(false, 0, 0, 0, sw.Elapsed, "Sync cancelled.");
        }
        catch (Exception) when (_isDisposed)
        {
            return new ClientSyncResult(false, 0, 0, 0, sw.Elapsed, "Coordinator disposed.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sync cycle failed with exception");
            LastError = ex.Message;
            if (ex is System.Net.Http.HttpRequestException || ex is System.IO.IOException || ex is TimeoutException || ex is OperationCanceledException)
            {
                IsServerUnreachable = true;
                var delay = BackoffPolicy.RecordFailure();
                try { _periodicTimer?.Change(delay, delay); } catch (ObjectDisposedException) { }
            }
            _activityService?.LogActivity($"Sync failed: {ex.Message}", "Sync");
            var result = new ClientSyncResult(false, 0, 0, 1, sw.Elapsed, ex.Message);
            SyncCompleted?.Invoke(this, new CoordinatorSyncCompletedEventArgs { Result = result });
            return result;
        }
        finally
        {
            IsSynchronizing = false;
            if (_isDisposed)
            {
                _guardedDb?.Dispose();
                _engine?.Dispose();
            }
            try
            {
                _syncLock.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private string GetSyncDatabasePath() => Path.Combine(_localFolderPath, ".foldersyncer", "sharpsync.db");

    /// <summary>
    /// Returns a snapshot of the last known sync state rows stored in the local SharpSync database.
    /// Safe to call while disconnected or paused.
    /// </summary>
    public async Task<IReadOnlyList<SyncState>> GetLastKnownSyncStatesAsync(CancellationToken cancellationToken = default)
    {
        if (_isDisposed)
        {
            return Array.Empty<SyncState>();
        }

        var db = _guardedDb;
        if (db == null)
        {
            return await SyncStateSnapshotReader.ReadFromFolderAsync(_localFolderPath, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (!_dbInitialized)
            {
                await db.InitializeAsync(cancellationToken).ConfigureAwait(false);
                _dbInitialized = true;
            }

            var states = await db.GetAllSyncStatesAsync(cancellationToken).ConfigureAwait(false);
            return states.ToList();
        }
        catch
        {
            return Array.Empty<SyncState>();
        }
    }

    private static bool IsReadonlyDatabaseError(Exception? ex)
    {
        while (ex != null)
        {
            if (!string.IsNullOrWhiteSpace(ex.Message) &&
                (ex.Message.Contains("readonly database", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("SQLITE_READONLY", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }

    private async Task<(bool Recovered, string? Error)> TryRecoverLocalDatabaseAsync(string encounteredIssue, CancellationToken ct)
    {
        var metaDir = Path.Combine(_localFolderPath, ".foldersyncer");
        var dbPath = GetSyncDatabasePath();
        var actionsTaken = new List<string>();

        _logger.LogWarning(
            "Local sync database issue encountered for '{DbPath}': {Issue}. Attempting automatic recovery...",
            dbPath,
            encounteredIssue);

        try
        {
            var policy = Policy;

            // 1. Dispose stale SQLite handles and engine
            try { _guardedDb?.Dispose(); } catch { }
            try { _engine?.Dispose(); } catch { }
            _guardedDb = null;
            _engine = null;
            _dbInitialized = false;
            actionsTaken.Add("closed stale SQLite connection");

            // 2. Ensure .foldersyncer metadata directory exists and is writable
            if (!Directory.Exists(metaDir))
            {
                Directory.CreateDirectory(metaDir);
                actionsTaken.Add("recreated missing '.foldersyncer' directory");
            }
            else if (!OperatingSystem.IsWindows())
            {
                try
                {
                    var mode = File.GetUnixFileMode(metaDir);
                    var desired = mode | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    if (mode != desired)
                    {
                        File.SetUnixFileMode(metaDir, desired);
                        actionsTaken.Add("restored user read/write/execute permissions on '.foldersyncer'");
                    }
                }
                catch { }
            }

            // 3. Clear read-only attributes / permissions on sharpsync.db and sidecar files (-wal, -shm, -journal)
            string[] dbFiles = [dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal"];
            var fixedReadOnlyFiles = false;
            foreach (var file in dbFiles)
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    fixedReadOnlyFiles = true;
                }

                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        var mode = File.GetUnixFileMode(file);
                        var desired = mode | UnixFileMode.UserRead | UnixFileMode.UserWrite;
                        if (mode != desired)
                        {
                            File.SetUnixFileMode(file, desired);
                            fixedReadOnlyFiles = true;
                        }
                    }
                    catch { }
                }
            }

            if (fixedReadOnlyFiles)
            {
                actionsTaken.Add("cleared read-only permissions on sync database files");
            }

            // 4. Reinitialize sync engine and SQLite database
            InitializeEngine(policy);
            await _guardedDb!.InitializeAsync(ct);
            _dbInitialized = true;
            actionsTaken.Add("reinitialized sync database and engine");

            var fixSummary = string.Join(", ", actionsTaken);
            _logger.LogInformation(
                "Local sync database auto-recovery succeeded for '{DbPath}'. Issue: {Issue} | Fix applied: {Fix}",
                dbPath,
                encounteredIssue,
                fixSummary);

            _activityService?.LogActivity(
                $"Auto-fixed local sync database (Issue: {encounteredIssue}; Fix: {fixSummary})",
                "Sync");

            return (true, null);
        }
        catch (Exception ex)
        {
            var fixSummary = actionsTaken.Count > 0 ? string.Join(", ", actionsTaken) : "none";
            _logger.LogError(
                ex,
                "Local sync database auto-recovery failed for '{DbPath}'. Issue: {Issue} | Attempted fix: {Fix}",
                dbPath,
                encounteredIssue,
                fixSummary);

            _activityService?.LogActivity(
                $"Local sync database auto-fix failed (Issue: {encounteredIssue}; Attempted: {fixSummary}; Error: {ex.Message})",
                "Sync");

            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Mitigating Risk R8: Pre-sync check for both-new untracked files.
    /// If a file exists locally and on remote with matching hashes, records it as Synced
    /// before the engine executes, preventing parallel upload + download races.
    /// </summary>
    private async Task ExecuteSeedingPassAsync(CancellationToken cancellationToken)
    {
        if (_guardedDb == null || _currentSnapshot == null || _localStorage == null)
            return;

        // Clear or reset previously failed SyncState entries so SharpSync retries them on this run
        // instead of skipping them because LocalHash/LocalModified match the errored row.
        var allStates = await _guardedDb.GetAllSyncStatesAsync(cancellationToken);
        foreach (var state in allStates)
        {
            if (state.Status == SyncStatus.Error)
            {
                if (string.IsNullOrEmpty(state.ETag))
                {
                    _logger.LogInformation("Clearing failed untracked SyncState for '{Path}' so it retries.", state.Path);
                    await _guardedDb.DeleteSyncStateAsync(state.Path, cancellationToken);
                }
                else
                {
                    _logger.LogInformation("Resetting failed SyncState for '{Path}' back to last synced baseline (v{ETag}) so it retries.", state.Path, state.ETag);
                    state.Status = SyncStatus.Synced;
                    state.ErrorMessage = null;
                    await _guardedDb.UpdateSyncStateAsync(state, cancellationToken);
                }
            }
        }

        var remoteItems = _currentSnapshot.GetAllItems();
        foreach (var remote in remoteItems)
        {
            if (remote.IsDeleted)
                continue;

            var normPath = RemoteSnapshot.NormalizePath(remote.Path);
            var localFullPath = Path.Combine(_localFolderPath, normPath.Replace('/', Path.DirectorySeparatorChar));
            var existsLocally = remote.IsDirectory ? Directory.Exists(localFullPath) : File.Exists(localFullPath);

            if (!existsLocally)
            {
                // If the item is missing locally but has a newer server version than what we last
                // synced (e.g., it was restored from Trash), clear the stale SyncState so SharpSync
                // downloads it rather than treating the missing local file as a new deletion.
                var tracked = await _guardedDb.GetSyncStateAsync(normPath, cancellationToken);
                if (tracked != null && tracked.ETag != remote.Version.ToString())
                {
                    _logger.LogInformation("Clearing stale sync state for restored/updated remote item '{Path}' (tracked ETag={TrackedETag}, server v{ServerVersion})",
                        normPath, tracked.ETag, remote.Version);
                    await _guardedDb.DeleteSyncStateAsync(normPath, cancellationToken);
                }
                continue;
            }

            if (remote.IsDirectory)
            {
                var existingDirState = await _guardedDb.GetSyncStateAsync(normPath, cancellationToken);
                if (existingDirState == null || existingDirState.Status != SyncStatus.Synced)
                {
                    _logger.LogDebug("Seeding pass: matched existing directory '{Path}'", normPath);
                    var seededDir = new SyncState
                    {
                        Path = normPath,
                        IsDirectory = true,
                        LocalSize = 0,
                        RemoteSize = 0,
                        LocalModified = Directory.GetLastWriteTimeUtc(localFullPath),
                        RemoteModified = remote.LastModifiedUtc,
                        LastSyncTime = DateTime.UtcNow,
                        Status = SyncStatus.Synced,
                        ETag = remote.Version.ToString()
                    };

                    await _guardedDb.UpdateSyncStateAsync(seededDir, cancellationToken);
                }
                continue;
            }

            var localHash = await _localStorage.ComputeHashAsync(normPath, cancellationToken);
            var remoteHash = HashConverter.HexToBase64(remote.Sha256) ?? string.Empty;

            var existingState = await _guardedDb.GetSyncStateAsync(normPath, cancellationToken);
            if (string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
            {
                if (existingState == null || existingState.Status != SyncStatus.Synced)
                {
                    _logger.LogInformation("Seeding pass: matched identical file '{Path}'", normPath);
                    var seeded = new SyncState
                    {
                        Path = normPath,
                        IsDirectory = false,
                        LocalHash = localHash,
                        RemoteHash = remoteHash,
                        LocalSize = new FileInfo(localFullPath).Length,
                        RemoteSize = remote.Size,
                        LocalModified = File.GetLastWriteTimeUtc(localFullPath),
                        RemoteModified = remote.LastModifiedUtc,
                        LastSyncTime = DateTime.UtcNow,
                        Status = SyncStatus.Synced,
                        ETag = remote.Version.ToString()
                    };

                    await _guardedDb.UpdateSyncStateAsync(seeded, cancellationToken);
                }
            }
            else if (existingState == null)
            {
                // Both-new untracked file with DIFFERENT content: seed a divergent baseline state
                // so SharpSync detects BothModified, fires ConflictDetected, and invokes PolicyConflictResolver
                // instead of racing a parallel upload + download and silently overwriting data.
                _logger.LogInformation("Seeding pass: detected divergent both-new file '{Path}'; priming conflict resolution.", normPath);
                var conflictBaseline = new SyncState
                {
                    Path = normPath,
                    IsDirectory = false,
                    LocalHash = "__both_new_conflict__",
                    RemoteHash = "__both_new_conflict__",
                    LocalSize = -1,
                    RemoteSize = -1,
                    LocalModified = DateTime.UnixEpoch,
                    RemoteModified = DateTime.UnixEpoch,
                    LastSyncTime = DateTime.UnixEpoch,
                    Status = SyncStatus.Synced,
                    ETag = null
                };

                await _guardedDb.UpdateSyncStateAsync(conflictBaseline, cancellationToken);
            }
        }
    }

    public void StartBackgroundSync(TimeSpan? periodicInterval = null, TimeSpan? cooldown = null, TimeSpan? maxWait = null)
    {
        if (_watcher != null) return;

        if (cooldown.HasValue) CooldownDuration = cooldown.Value;
        if (maxWait.HasValue) MaxWaitDuration = maxWait.Value;

        // 1. FileSystemWatcher with debouncing
        _watcher = new FileSystemWatcher(_localFolderPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        _watcher.Changed += OnFileSystemEvent;
        _watcher.Created += OnFileSystemEvent;
        _watcher.Deleted += OnFileSystemEvent;
        _watcher.Renamed += OnFileSystemEvent;
        _watcher.EnableRaisingEvents = true;

        // 2. Periodic background scan
        _periodicInterval = periodicInterval ?? TimeSpan.FromMinutes(5);
        var interval = _periodicInterval;
        _periodicTimer = new Timer(async _ =>
        {
            if (_isDisposed) return;
            try
            {
                if (!IsPaused && !IsSynchronizing)
                {
                    _logger.LogInformation("Periodic background sync timer fired.");
                    await RunSyncAsync(_disposeCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Canceled during shutdown
            }
            catch (ObjectDisposedException)
            {
                // Coordinator disposed while timer callback was in flight
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    _logger.LogError(ex, "Error in periodic background sync timer.");
                }
            }
        }, null, interval, interval);

        _logger.LogInformation("Background sync started for '{Folder}' (Periodic: {PeriodicSec}s, Cooldown: {CooldownSec}s, MaxWait: {MaxWaitSec}s)",
            _localFolderPath, interval.TotalSeconds, CooldownDuration.TotalSeconds, MaxWaitDuration.TotalSeconds);
    }

    public void StopBackgroundSync()
    {
        if (_watcher != null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch { }
            _watcher = null;
        }

        try
        {
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _debounceTimer?.Dispose();
        }
        catch { }
        _debounceTimer = null;
        _firstChangeTimeUtc = null;

        try
        {
            _periodicTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _periodicTimer?.Dispose();
        }
        catch { }
        _periodicTimer = null;

        _logger.LogInformation("Background sync stopped.");
    }

    public void TriggerFileSystemChange(string path, WatcherChangeTypes changeType)
    {
        OnFileSystemEvent(this, new FileSystemEventArgs(changeType, _localFolderPath, path));
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (_isDisposed)
            return;

        // Ignore internal sync metadata folder
        if (e.FullPath.Contains(".foldersyncer"))
            return;

        // Ignore temporary editor files
        var name = e.Name ?? string.Empty;
        if (name.StartsWith("~") || name.StartsWith(".#") || name.EndsWith(".tmp") || name.EndsWith(".swp") || name.EndsWith(".crswap"))
            return;

        // Ignore conflict files created by resolver
        if (name.Contains("(conflict "))
            return;

        if (e is RenamedEventArgs renamed)
        {
            _logger.LogInformation("Local file/folder rename detected: '{OldPath}' -> '{NewPath}'", renamed.OldName, renamed.Name);
            _activityService?.LogActivity($"You renamed {renamed.OldName} to {renamed.Name}", "File");
        }
        else
        {
            _logger.LogInformation("Local file/folder {ChangeType} detected: '{Path}'", e.ChangeType, e.Name);
            if (e.ChangeType == WatcherChangeTypes.Created)
            {
                _activityService?.LogActivity($"You created {e.Name}", "File");
            }
            else if (e.ChangeType == WatcherChangeTypes.Deleted)
            {
                _activityService?.LogActivity($"You deleted {e.Name}", "File");
            }
            else if (e.ChangeType == WatcherChangeTypes.Changed)
            {
                _activityService?.LogActivity($"You modified {e.Name}", "File");
            }
        }

        lock (_debounceLock)
        {
            var now = DateTime.UtcNow;
            _firstChangeTimeUtc ??= now;

            // Compute delay until trigger: whichever is shorter between remaining cooldown and remaining max wait
            var elapsedSinceFirst = now - _firstChangeTimeUtc.Value;
            var remainingMaxWait = MaxWaitDuration - elapsedSinceFirst;
            if (remainingMaxWait < TimeSpan.Zero) remainingMaxWait = TimeSpan.Zero;

            var delay = remainingMaxWait < CooldownDuration ? remainingMaxWait : CooldownDuration;
            var delayMs = (int)Math.Max(50, delay.TotalMilliseconds);

            if (_debounceTimer == null)
            {
                _debounceTimer = new Timer(async _ =>
                {
                    if (_isDisposed) return;
                    try
                    {
                        lock (_debounceLock)
                        {
                            _firstChangeTimeUtc = null;
                        }

                        if (_isDisposed) return;

                        if (!IsPaused && !IsSynchronizing)
                        {
                            _logger.LogInformation("Cooldown elapsed for local changes; starting sync.");
                            await RunSyncAsync(_disposeCts.Token);
                        }
                        else if (!_isDisposed)
                        {
                            _pendingSyncRequested = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Canceled during shutdown
                    }
                    catch (ObjectDisposedException)
                    {
                        // Coordinator disposed while debounce callback was in flight
                    }
                    catch (Exception ex)
                    {
                        if (!_isDisposed)
                        {
                            _logger.LogError(ex, "Error in file watcher cooldown sync.");
                        }
                    }
                }, null, delayMs, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(delayMs, Timeout.Infinite);
            }
        }
    }

    public async Task PauseAsync()
    {
        if (_engine != null && !IsPaused)
        {
            await _engine.PauseAsync();
            IsPaused = true;
            _logger.LogInformation("Sync engine paused.");
        }
    }

    public async Task ResumeAsync()
    {
        if (_engine != null && IsPaused)
        {
            await _engine.ResumeAsync();
            IsPaused = false;
            _logger.LogInformation("Sync engine resumed.");
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        StopBackgroundSync();

        // Allow any in-flight canceled sync up to 200ms to exit gracefully before disposing DB and engine
        try
        {
            _syncLock.Wait(200);
        }
        catch { }

        try
        {
            _guardedDb?.Dispose();
            _engine?.Dispose();
        }
        catch { }

        try
        {
            _syncLock.Dispose();
            _disposeCts.Dispose();
        }
        catch { }
    }
}
