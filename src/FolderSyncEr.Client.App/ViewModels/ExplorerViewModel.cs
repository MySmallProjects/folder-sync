using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Storage;
using FolderSyncEr.Contracts;
using Oire.SharpSync.Core;
using Oire.SharpSync.Database;

namespace FolderSyncEr.Client.App.ViewModels;

public sealed record ExplorerAccountContext(
    IFileSyncApi? Api,
    string? SyncFolderPath,
    bool IsEnabled,
    bool IsPaused,
    bool IsConnected,
    bool IsLoggedIn,
    DateTime? LastSuccessfulSyncUtc,
    Func<CancellationToken, Task<IReadOnlyList<SyncState>>>? ReadLastKnownStatesAsync = null,
    Func<Task>? RequestSyncAsync = null,
    IClientActivityService? ActivityService = null,
    string? AccountId = null,
    string? AccountLabel = null
);

public partial class ExplorerViewModel : ViewModelBase
{
    public const string StatusInSync = "In sync";
    public const string StatusLocalNewer = "Local newer";
    public const string StatusServerNewer = "Server newer";
    public const string StatusLocalOnly = "Local only";
    public const string StatusPendingDelete = "Pending delete";
    public const string StatusDeleted = "Deleted";
    public const string StatusConflict = "Conflict";
    public const string StatusError = "Error";

    private const int MaxCopyNameAttempts = 20;

    private static readonly IBrush InSyncBrush = Brush.Parse("#10B981");
    private static readonly IBrush LocalNewerBrush = Brush.Parse("#3B82F6");
    private static readonly IBrush LocalOnlyBrush = Brush.Parse("#06B6D4");
    private static readonly IBrush ServerNewerBrush = Brush.Parse("#8B5CF6");
    private static readonly IBrush PendingDeleteBrush = Brush.Parse("#F59E0B");
    private static readonly IBrush ConflictBrush = Brush.Parse("#F59E0B");
    private static readonly IBrush ErrorBrush = Brush.Parse("#EF4444");
    private static readonly IBrush DeletedBrush = Brush.Parse("#F87171");
    private static readonly IBrush NeutralBrush = Brush.Parse("#9CA3AF");
    private static readonly IBrush StatusSuccessBrush = Brush.Parse("#34D399");
    private static readonly IBrush StatusErrorBrush = Brush.Parse("#F87171");

    private readonly Func<ExplorerAccountContext?> _getContext;
    private readonly HashSet<string> _expandedPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _statusDismissCts;
    private IndexNode? _rootIndex;
    private bool _suppressShowDeletedRefresh;
    private Func<Task>? _pendingConfirmAction;

    public TimeSpan StatusAutoDismissDelay { get; set; } = TimeSpan.FromSeconds(6);

    [ObservableProperty]
    private ObservableCollection<ExplorerItemViewModel> _rootItems = new();

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedStatusFilter = "All";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyTrashButton))]
    [NotifyPropertyChangedFor(nameof(CanEmptyTrash))]
    private bool _showDeleted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyTrashButton))]
    [NotifyPropertyChangedFor(nameof(CanEmptyTrash))]
    private bool _canShowDeleted;

    [ObservableProperty]
    private string _showDeletedToolTip = "Show soft-deleted files from the server";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEmptyTrash))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerDeletedItems))]
    [NotifyPropertyChangedFor(nameof(CanEmptyTrash))]
    private int _serverDeletedCount;

    [ObservableProperty]
    private bool _isConfirmVisible;

    [ObservableProperty]
    private string _confirmTitle = string.Empty;

    [ObservableProperty]
    private string _confirmMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBrush))]
    private bool _isStatusError;

    public bool ShowEmptyTrashButton => ShowDeleted && CanShowDeleted;
    public bool HasServerDeletedItems => ServerDeletedCount > 0;
    public bool CanEmptyTrash => ShowEmptyTrashButton && HasServerDeletedItems && !IsBusy;
    public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);
    public IBrush StatusBrush => IsStatusError ? StatusErrorBrush : StatusSuccessBrush;

    [ObservableProperty]
    private bool _isTreeEnabled;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string _emptyStateMessage = "No local sync folder configured.";

    [ObservableProperty]
    private bool _showOfflineBanner;

    [ObservableProperty]
    private string _offlineBannerText = string.Empty;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private ExplorerItemViewModel? _selectedItem;

    [ObservableProperty]
    private bool _isInspectorOpen;

    [ObservableProperty]
    private bool _areAllFilesInSync;

    public bool IsDirty { get; private set; }

    public IReadOnlyList<string> StatusFilters { get; } = new[]
    {
        "All",
        StatusInSync,
        StatusLocalNewer,
        StatusServerNewer,
        StatusLocalOnly,
        StatusPendingDelete,
        StatusConflict,
        "Errors",
        StatusDeleted
    };

    public ExplorerViewModel(Func<ExplorerAccountContext?> getContext)
    {
        _getContext = getContext ?? throw new ArgumentNullException(nameof(getContext));
    }

    partial void OnSearchQueryChanged(string value) => RebuildVisibleTree();

    partial void OnSelectedStatusFilterChanged(string value) => RebuildVisibleTree();

    partial void OnShowDeletedChanged(bool value)
    {
        if (_suppressShowDeletedRefresh)
        {
            return;
        }

        _ = RefreshAsync();
    }

    private CancellationTokenSource? _historyCts;

    partial void OnSelectedItemChanged(ExplorerItemViewModel? value)
    {
        try
        {
            _historyCts?.Cancel();
            _historyCts?.Dispose();
        }
        catch { }
        _historyCts = null;

        if (value == null || value.IsPlaceholder)
        {
            IsInspectorOpen = false;
            return;
        }

        IsInspectorOpen = true;

        if (!value.IsDirectory && !string.IsNullOrWhiteSpace(value.ServerFileId))
        {
            var cts = new CancellationTokenSource();
            _historyCts = cts;
            _ = LoadSelectedFileHistorySizeAsync(value, cts.Token);
        }
    }

    private async Task LoadSelectedFileHistorySizeAsync(ExplorerItemViewModel item, CancellationToken ct)
    {
        var ctx = _getContext();
        if (ctx?.Api == null || !ctx.IsConnected || !ctx.IsLoggedIn || string.IsNullOrWhiteSpace(item.ServerFileId))
        {
            item.ServerHistorySizeText = "—";
            return;
        }

        item.ServerHistorySizeText = "Loading...";
        try
        {
            var versions = await ctx.Api.GetFileVersionsAsync(item.ServerFileId, ct);
            if (ct.IsCancellationRequested) return;

            var oldVersions = versions.Where(v => !v.IsCurrent).ToList();
            if (oldVersions.Count == 0)
            {
                RunOnUi(() => item.ServerHistorySizeText = "0 B (no older versions)");
            }
            else
            {
                var totalBytes = oldVersions.Sum(v => v.Size);
                var label = $"{ExplorerItemViewModel.FormatBytes(totalBytes)} ({oldVersions.Count} {(oldVersions.Count == 1 ? "older version" : "older versions")})";
                RunOnUi(() => item.ServerHistorySizeText = label);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            RunOnUi(() => item.ServerHistorySizeText = "—");
        }
    }

    [RelayCommand]
    public void CloseInspector()
    {
        IsInspectorOpen = false;
        SelectedItem = null;
    }

    [RelayCommand]
    public void DismissStatusMessage()
    {
        CancelStatusAutoDismiss();
        StatusMessage = string.Empty;
    }

    [RelayCommand]
    public async Task RestoreSelectedItemAsync()
    {
        var item = SelectedItem;
        if (item == null || !item.CanRestoreOrPurge || string.IsNullOrWhiteSpace(item.ServerFileId))
        {
            return;
        }

        var ctx = _getContext();
        if (ctx?.Api == null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            string? targetPath = null;
            var dateTag = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (LocalPathExists(ctx.SyncFolderPath, item.RelativePath))
            {
                targetPath = BuildCopyPath(item.RelativePath, item.IsDirectory, dateTag, 1);
            }

            var attempt = 1;
            TrashActionResult<RestoreResponse> result;
            while (true)
            {
                if (targetPath != null && LocalPathExists(ctx.SyncFolderPath, targetPath) && attempt < MaxCopyNameAttempts)
                {
                    attempt++;
                    targetPath = BuildCopyPath(item.RelativePath, item.IsDirectory, dateTag, attempt);
                    continue;
                }

                result = await ctx.Api.RestoreDeletedItemAsync(item.ServerFileId, targetPath);

                if (result.IsConflict && targetPath != null && attempt < MaxCopyNameAttempts)
                {
                    attempt++;
                    targetPath = BuildCopyPath(item.RelativePath, item.IsDirectory, dateTag, attempt);
                    continue;
                }

                break;
            }

            if (!result.IsSuccess || result.Value == null)
            {
                SetStatus($"Restore failed for '{item.RelativePath}': {result.ErrorMessage}", isError: true);
                return;
            }

            var restoredPath = result.Value.Path;
            var countText = result.Value.RestoredCount > 1 ? $" ({result.Value.RestoredCount} items)" : string.Empty;
            SetStatus(targetPath == null
                ? $"Restored '{restoredPath}'{countText}. It will reappear in your sync folder shortly."
                : $"'{item.RelativePath}' already exists locally, so it was restored as '{restoredPath}'{countText}.",
                isError: false);

            LogScopedActivity(ctx, $"Restored {Path.GetFileName(restoredPath)}", "File");

            await RefreshAsync();

            if (ctx.RequestSyncAsync != null)
            {
                try
                {
                    await ctx.RequestSyncAsync();
                }
                catch
                {
                    // Background sync will pick it up later
                }
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Restore failed for '{item.RelativePath}': {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void RequestPurgeSelectedItem()
    {
        var item = SelectedItem;
        if (item == null || !item.CanRestoreOrPurge || string.IsNullOrWhiteSpace(item.ServerFileId))
        {
            return;
        }

        var what = item.IsDirectory
            ? $"the folder '{item.RelativePath}'" + (item.FolderFileCount > 0 ? $" and its deleted contents" : string.Empty)
            : $"'{item.RelativePath}'";

        ShowConfirm(
            "Delete forever?",
            $"This permanently deletes {what} from the server, including all stored versions. This cannot be undone.",
            async () =>
            {
                var ctx = _getContext();
                if (ctx?.Api == null) return;

                var result = await ctx.Api.PurgeDeletedItemAsync(item.ServerFileId);
                if (result.IsSuccess && result.Value != null)
                {
                    SetStatus($"Permanently deleted '{item.RelativePath}' ({ExplorerItemViewModel.FormatBytes(result.Value.FreedBytes)} freed).", isError: false);
                    LogScopedActivity(ctx, $"You deleted {item.Name} forever", "File");
                    CloseInspector();
                }
                else
                {
                    SetStatus($"Could not delete '{item.RelativePath}': {result.ErrorMessage}", isError: true);
                }

                await RefreshAsync();
            });
    }

    [RelayCommand]
    public void RequestEmptyTrash()
    {
        if (!CanEmptyTrash)
        {
            return;
        }

        ShowConfirm(
            "Empty trash?",
            $"This permanently deletes all {ServerDeletedCount} deleted item(s) from the server, including all stored versions. This cannot be undone.",
            async () =>
            {
                var ctx = _getContext();
                if (ctx?.Api == null) return;

                var result = await ctx.Api.EmptyTrashAsync();
                SetStatus($"Trash emptied: {result.PurgedCount} item(s) permanently deleted ({ExplorerItemViewModel.FormatBytes(result.FreedBytes)} freed).", isError: false);
                LogScopedActivity(ctx, "Trash emptied", "File");

                if (SelectedItem?.IsServerDeleted == true)
                {
                    CloseInspector();
                }

                await RefreshAsync();
            });
    }

    [RelayCommand]
    public async Task ConfirmYesAsync()
    {
        var action = _pendingConfirmAction;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
        if (action == null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            SetStatus($"Operation failed: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void ConfirmNo()
    {
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
    }

    private void ShowConfirm(string title, string message, Func<Task> onConfirm)
    {
        ConfirmTitle = title;
        ConfirmMessage = message;
        _pendingConfirmAction = onConfirm;
        IsConfirmVisible = true;
    }

    private void SetStatus(string message, bool isError)
    {
        CancelStatusAutoDismiss();
        IsStatusError = isError;
        StatusMessage = message;

        if (!string.IsNullOrEmpty(message) && StatusAutoDismissDelay > TimeSpan.Zero)
        {
            var cts = new CancellationTokenSource();
            _statusDismissCts = cts;
            var delay = StatusAutoDismissDelay;
            _ = AutoDismissStatusAfterDelayAsync(cts, delay);
        }
    }

    private async Task AutoDismissStatusAfterDelayAsync(CancellationTokenSource cts, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, cts.Token).ConfigureAwait(false);
            RunOnUi(() =>
            {
                if (ReferenceEquals(_statusDismissCts, cts) && !cts.IsCancellationRequested)
                {
                    StatusMessage = string.Empty;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelStatusAutoDismiss()
    {
        try
        {
            _statusDismissCts?.Cancel();
            _statusDismissCts?.Dispose();
        }
        catch
        {
        }
        _statusDismissCts = null;
    }

    private static void LogScopedActivity(ExplorerAccountContext ctx, string message, string category)
    {
        ctx.ActivityService?.LogActivity(message, category, accountId: ctx.AccountId, accountLabel: ctx.AccountLabel);
    }

    private static bool LocalPathExists(string? syncFolder, string relPath)
    {
        if (string.IsNullOrWhiteSpace(syncFolder)) return false;
        var full = Path.Combine(syncFolder, relPath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(full) || Directory.Exists(full);
    }

    internal static string BuildCopyPath(string originalPath, bool isDirectory, string dateTag, int attempt)
    {
        var slash = originalPath.LastIndexOf('/');
        var dir = slash >= 0 ? originalPath[..(slash + 1)] : string.Empty;
        var name = slash >= 0 ? originalPath[(slash + 1)..] : originalPath;

        var suffix = attempt <= 1
            ? $" (restored {dateTag})"
            : $" (restored {dateTag} {attempt})";

        if (isDirectory)
        {
            return dir + name + suffix;
        }

        var dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            return dir + name[..dot] + suffix + name[dot..];
        }
        return dir + name + suffix;
    }

    public void MarkDirty()
    {
        IsDirty = true;
    }

    public async Task RefreshIfDirtyAsync()
    {
        if (IsDirty || _rootIndex == null)
        {
            await RefreshAsync();
        }
    }

    public void Clear()
    {
        CancelInFlightRefresh();
        CancelStatusAutoDismiss();
        _rootIndex = null;
        _expandedPaths.Clear();
        IsDirty = false;
        RootItems = new ObservableCollection<ExplorerItemViewModel>();
        SelectedItem = null;
        IsInspectorOpen = false;
        IsTreeEnabled = false;
        IsEmpty = false;
        AreAllFilesInSync = false;
        ServerDeletedCount = 0;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
        StatusMessage = string.Empty;
        ShowOfflineBanner = false;
        OfflineBannerText = string.Empty;
        SummaryText = string.Empty;
        UpdateShowDeletedAvailability(canUseLiveServer: false, reason: "Select an account to view deleted files.");
        EmptyStateMessage = "No account selected.";
    }

    public void ResetForAccountSwitch()
    {
        CancelStatusAutoDismiss();
        _expandedPaths.Clear();
        SelectedItem = null;
        IsInspectorOpen = false;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
        StatusMessage = string.Empty;
        ServerDeletedCount = 0;
        _rootIndex = null;
        IsDirty = true;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        CancelInFlightRefresh();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var ct = cts.Token;

        var ctx = _getContext();
        if (ctx == null)
        {
            RunOnUi(Clear);
            return;
        }

        var syncFolder = ctx.SyncFolderPath;
        if (string.IsNullOrWhiteSpace(syncFolder) || !Directory.Exists(syncFolder))
        {
            var reason = GetOfflineReason(ctx);
            RunOnUi(() =>
            {
                _rootIndex = null;
                RootItems = new ObservableCollection<ExplorerItemViewModel>();
                SelectedItem = null;
                IsInspectorOpen = false;
                IsTreeEnabled = false;
                IsEmpty = false;
                AreAllFilesInSync = false;
                IsDirty = false;
                SummaryText = string.Empty;
                ShowOfflineBanner = false;
                OfflineBannerText = string.Empty;
                UpdateShowDeletedAvailability(false, "Configure a local sync folder and connect to view deleted files.");
                EmptyStateMessage = string.IsNullOrWhiteSpace(syncFolder)
                    ? "No local sync folder configured for this account. Set a sync folder in Accounts or Settings to browse files."
                    : $"Configured sync folder was not found on disk: {syncFolder}";
            });
            return;
        }

        var canQueryServer = ctx.IsEnabled && !ctx.IsPaused && ctx.IsConnected && ctx.IsLoggedIn && ctx.Api != null;
        var offlineReason = GetOfflineReason(ctx);

        RunOnUi(() =>
        {
            IsTreeEnabled = true;
            IsLoading = true;
            UpdateShowDeletedAvailability(canQueryServer, offlineReason);
        });

        try
        {
            // Capture currently expanded paths before rebuilding so open folders stay expanded
            CaptureExpandedPaths();
            var previousSelectedPath = SelectedItem?.RelativePath;
            var includeDeleted = canQueryServer && ShowDeleted;

            // 1. Fast metadata-only scan of the local sync folder
            var (localFiles, localDirs) = await Task.Run(() => ScanLocalDirectory(syncFolder, ct), ct);
            ct.ThrowIfCancellationRequested();

            // 2. Read last known sync state from .foldersyncer/sharpsync.db
            IReadOnlyList<SyncState> dbStates = Array.Empty<SyncState>();
            if (ctx.ReadLastKnownStatesAsync != null)
            {
                try
                {
                    dbStates = await ctx.ReadLastKnownStatesAsync(ct);
                }
                catch
                {
                    dbStates = Array.Empty<SyncState>();
                }
            }
            ct.ThrowIfCancellationRequested();

            // 3. Optionally fetch live remote file list (paginated) when online & active
            var remoteReachable = false;
            var remoteActiveFiles = new Dictionary<string, FileDto>(StringComparer.OrdinalIgnoreCase);
            var remoteActiveDirs = new Dictionary<string, FileDto>(StringComparer.OrdinalIgnoreCase);
            var remoteDeletedItems = new Dictionary<string, FileDto>(StringComparer.OrdinalIgnoreCase);

            if (canQueryServer && ctx.Api != null)
            {
                try
                {
                    var allRemote = await FetchAllRemoteFilesAsync(ctx.Api, includeDeleted, ct);
                    remoteReachable = true;

                    foreach (var dto in allRemote)
                    {
                        var norm = RemoteSnapshot.NormalizePath(dto.Path);
                        if (string.IsNullOrEmpty(norm))
                        {
                            continue;
                        }

                        if (dto.IsDeleted)
                        {
                            remoteDeletedItems[norm] = dto;
                        }
                        else if (dto.IsDirectory)
                        {
                            remoteActiveDirs[norm] = dto;
                        }
                        else
                        {
                            remoteActiveFiles[norm] = dto;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    remoteReachable = false;
                }
            }

            ct.ThrowIfCancellationRequested();

            // 4. Build the lightweight in-memory tree index with rolled-up folder statuses
            var rootIndex = BuildIndex(
                localFiles,
                localDirs,
                dbStates,
                remoteActiveFiles,
                remoteActiveDirs,
                remoteDeletedItems,
                remoteReachable,
                includeDeleted);

            var isOffline = !remoteReachable;
            var bannerText = isOffline
                ? BuildOfflineBannerText(ctx, canQueryServer)
                : string.Empty;
            var summary = BuildSummaryText(rootIndex);
            var allInSync = remoteReachable &&
                            rootIndex.SubtreeStatusCounts.All(kvp =>
                                string.Equals(kvp.Key, StatusInSync, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(kvp.Key, StatusDeleted, StringComparison.OrdinalIgnoreCase));

            RunOnUi(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _rootIndex = rootIndex;
                IsDirty = false;
                AreAllFilesInSync = allInSync;
                ServerDeletedCount = remoteDeletedItems.Count;
                ShowOfflineBanner = isOffline;
                OfflineBannerText = bannerText;
                if (isOffline)
                {
                    UpdateShowDeletedAvailability(false, GetOfflineToolTip(ctx, canQueryServer));
                }
                SummaryText = summary;
                RebuildVisibleTree(previousSelectedPath);
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer refresh or account switch
        }
        finally
        {
            RunOnUi(() =>
            {
                if (ReferenceEquals(_refreshCts, cts))
                {
                    IsLoading = false;
                }
            });
        }
    }

    private void CancelInFlightRefresh()
    {
        try
        {
            _refreshCts?.Cancel();
            _refreshCts?.Dispose();
        }
        catch
        {
        }
        _refreshCts = null;
    }

    private void UpdateShowDeletedAvailability(bool canUseLiveServer, string reason)
    {
        CanShowDeleted = canUseLiveServer;
        if (!canUseLiveServer)
        {
            if (ShowDeleted)
            {
                _suppressShowDeletedRefresh = true;
                try
                {
                    ShowDeleted = false;
                }
                finally
                {
                    _suppressShowDeletedRefresh = false;
                }
            }
            ShowDeletedToolTip = reason;
        }
        else
        {
            ShowDeletedToolTip = "Include soft-deleted files from the server";
        }
    }

    private static string GetOfflineReason(ExplorerAccountContext ctx)
    {
        if (!ctx.IsEnabled) return "Not available while account is disabled (disconnected).";
        if (ctx.IsPaused) return "Not available while account is paused (disconnected).";
        if (!ctx.IsConnected) return "Not available when disconnected from the server.";
        if (!ctx.IsLoggedIn) return "Not available while signed out.";
        return "Not available when disconnected from the server.";
    }

    private static string GetOfflineToolTip(ExplorerAccountContext ctx, bool attemptedLiveQuery)
    {
        if (attemptedLiveQuery)
        {
            return "Not available when disconnected — server could not be reached.";
        }
        return GetOfflineReason(ctx);
    }

    private static string BuildOfflineBannerText(ExplorerAccountContext ctx, bool attemptedLiveQuery)
    {
        var stateLabel = !ctx.IsEnabled
            ? "Account disabled"
            : ctx.IsPaused
                ? "Account paused"
                : !ctx.IsLoggedIn
                    ? "Signed out"
                    : attemptedLiveQuery
                        ? "Server unreachable"
                        : "Disconnected";

        var lastSync = ctx.LastSuccessfulSyncUtc.HasValue
            ? $"Last sync: {ctx.LastSuccessfulSyncUtc.Value:yyyy-MM-dd HH:mm:ss} UTC."
            : "No previous sync recorded.";

        return $"{stateLabel} — showing last known server state ({lastSync}) Local file changes update badges live.";
    }

    private static async Task<List<FileDto>> FetchAllRemoteFilesAsync(
        IFileSyncApi api,
        bool includeDeleted,
        CancellationToken ct)
    {
        var items = new List<FileDto>();
        string? cursor = null;

        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await api.ListFilesAsync(
                includeDeleted: includeDeleted,
                cursor: cursor,
                limit: 1000,
                ct: ct).ConfigureAwait(false);

            if (page.Items != null && page.Items.Count > 0)
            {
                items.AddRange(page.Items);
            }

            cursor = page.NextCursor;
        }
        while (!string.IsNullOrEmpty(cursor));

        return items;
    }

    private static (Dictionary<string, LocalFileEntry> files, HashSet<string> dirs) ScanLocalDirectory(
        string rootPath,
        CancellationToken ct)
    {
        var files = new Dictionary<string, LocalFileEntry>(StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(rootPath));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = current.EnumerateFileSystemInfos();
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();

                string rel;
                try
                {
                    rel = Path.GetRelativePath(rootPath, entry.FullName).Replace('\\', '/');
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rel) ||
                    rel.Equals(".foldersyncer", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith(".foldersyncer/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry is DirectoryInfo subDir)
                {
                    // Avoid following symlink loops
                    if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    dirs.Add(rel);
                    stack.Push(subDir);
                }
                else if (entry is FileInfo fi)
                {
                    try
                    {
                        files[rel] = new LocalFileEntry(fi.Length, fi.LastWriteTimeUtc);
                    }
                    catch
                    {
                        // Skip files that disappeared or are unreadable mid-scan
                    }
                }
            }
        }

        return (files, dirs);
    }

    private static IndexNode BuildIndex(
        Dictionary<string, LocalFileEntry> localFiles,
        HashSet<string> localDirs,
        IReadOnlyList<SyncState> dbStates,
        Dictionary<string, FileDto> remoteActiveFiles,
        Dictionary<string, FileDto> remoteActiveDirs,
        Dictionary<string, FileDto> remoteDeletedItems,
        bool remoteReachable,
        bool includeDeleted)
    {
        var root = new IndexNode
        {
            Name = "/",
            RelativePath = string.Empty,
            IsDirectory = true
        };

        var dbDict = new Dictionary<string, SyncState>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in dbStates)
        {
            var norm = RemoteSnapshot.NormalizePath(state.Path);
            if (!string.IsNullOrEmpty(norm))
            {
                dbDict[norm] = state;
            }
        }

        // 1. Ensure all local directories exist in the tree (including empty folders!)
        foreach (var dirPath in localDirs)
        {
            var dirNode = EnsurePath(root, dirPath, isDirectory: true);
            dirNode.LocalExists = true;
            if (remoteActiveDirs.TryGetValue(dirPath, out var rDir))
            {
                dirNode.ServerExists = true;
                dirNode.ServerVersion = rDir.Version;
                dirNode.ServerModifiedUtc = rDir.LastModifiedUtc;
                dirNode.UploadedAtUtc = rDir.UploadedAtUtc;
                dirNode.UploadedByDeviceId = rDir.UploadedByDeviceId;
            }
            else if (dbDict.TryGetValue(dirPath, out var dbDir) && dbDir.IsDirectory)
            {
                dirNode.ServerExists = true;
                dirNode.ServerVersion = ParseVersion(dbDir.ETag);
                dirNode.ServerModifiedUtc = dbDir.RemoteModified;
            }
        }

        // 2. Ensure remote active directories exist when online
        if (remoteReachable)
        {
            foreach (var (dirPath, rDir) in remoteActiveDirs)
            {
                var dirNode = EnsurePath(root, dirPath, isDirectory: true);
                dirNode.ServerExists = true;
                dirNode.ServerVersion = rDir.Version;
                dirNode.ServerModifiedUtc = rDir.LastModifiedUtc;
                dirNode.UploadedAtUtc = rDir.UploadedAtUtc;
                dirNode.UploadedByDeviceId = rDir.UploadedByDeviceId;
            }
        }

        // 3. Collect all active file paths from local disk, sync DB, and (if online) remote
        var allFilePaths = new HashSet<string>(localFiles.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in remoteActiveFiles.Keys)
        {
            allFilePaths.Add(k);
        }
        foreach (var (path, st) in dbDict)
        {
            if (!st.IsDirectory)
            {
                allFilePaths.Add(path);
            }
        }

        foreach (var filePath in allFilePaths)
        {
            var hasLocal = localFiles.TryGetValue(filePath, out var local);
            FileDto? remote = null;
            var hasRemote = remoteReachable && remoteActiveFiles.TryGetValue(filePath, out remote);
            SyncState? dbState = null;
            var hasDb = dbDict.TryGetValue(filePath, out dbState) && !dbState.IsDirectory;

            if (!hasLocal && !hasRemote && !hasDb)
            {
                continue;
            }

            // If online and the file is neither on disk nor on server (e.g. already deleted remotely), skip unless in remoteDeletedItems
            if (remoteReachable && !hasLocal && !hasRemote)
            {
                continue;
            }

            var node = EnsurePath(root, filePath, isDirectory: false);
            node.LocalExists = hasLocal;
            if (hasLocal)
            {
                node.LocalSize = local.Size;
                node.LocalModifiedUtc = local.LastModifiedUtc;
            }

            if (hasRemote && remote != null)
            {
                node.ServerFileId = remote.Id;
                node.ServerExists = true;
                node.ServerSize = remote.Size;
                node.ServerModifiedUtc = remote.LastModifiedUtc;
                node.ServerVersion = remote.Version;
                node.ServerSha256 = remote.Sha256;
                node.UploadedAtUtc = remote.UploadedAtUtc;
                node.UploadedByDeviceId = remote.UploadedByDeviceId;
            }
            else if (!remoteReachable && hasDb && dbState != null)
            {
                var hasKnownRemote = !string.IsNullOrEmpty(dbState.RemoteHash) ||
                                     !string.IsNullOrEmpty(dbState.ETag) ||
                                     dbState.RemoteModified.HasValue ||
                                     dbState.Status == SyncStatus.Synced;
                node.ServerExists = hasKnownRemote;
                node.ServerSize = dbState.RemoteSize;
                node.ServerModifiedUtc = dbState.RemoteModified;
                node.ServerVersion = ParseVersion(dbState.ETag);
            }

            if (hasDb && dbState != null && !string.IsNullOrWhiteSpace(dbState.ErrorMessage))
            {
                node.ErrorMessage = dbState.ErrorMessage;
            }

            ClassifyFileStatus(node, hasLocal, local, hasRemote ? remote : null, hasDb ? dbState : null, remoteReachable);
        }

        // 4. Add server-deleted (Trash) items when requested & online
        if (includeDeleted && remoteReachable)
        {
            foreach (var (delPath, delDto) in remoteDeletedItems)
            {
                var hasActiveCollision = allFilePaths.Contains(delPath) ||
                                         localDirs.Contains(delPath) ||
                                         remoteActiveDirs.ContainsKey(delPath);

                var node = hasActiveCollision
                    ? EnsureDeletedSiblingPath(root, delPath, isDirectory: delDto.IsDirectory)
                    : EnsurePath(root, delPath, isDirectory: delDto.IsDirectory);

                node.ServerFileId = delDto.Id;
                node.IsDeleted = true;
                node.IsServerDeleted = true;
                node.ServerExists = true;
                node.ServerSize = delDto.Size;
                node.ServerModifiedUtc = delDto.LastModifiedUtc;
                node.ServerVersion = delDto.Version;
                node.ServerSha256 = delDto.Sha256;
                node.UploadedAtUtc = delDto.UploadedAtUtc;
                node.UploadedByDeviceId = delDto.UploadedByDeviceId;
                node.SyncStatus = StatusDeleted;
                node.StatusToolTip = hasActiveCollision
                    ? "Soft-deleted on server (in Trash — another item exists at this path; restoring will save as a copy)"
                    : "Soft-deleted on server (in Trash)";
            }
        }

        // 5. Compute rolled-up folder stats & statuses bottom-up
        ComputeRollups(root);
        return root;
    }

    private static void ClassifyFileStatus(
        IndexNode node,
        bool hasLocal,
        LocalFileEntry local,
        FileDto? remote,
        SyncState? dbState,
        bool remoteReachable)
    {
        if (dbState?.Status == SyncStatus.Error)
        {
            node.SyncStatus = StatusError;
            node.StatusToolTip = !string.IsNullOrWhiteSpace(dbState.ErrorMessage)
                ? $"Sync error: {dbState.ErrorMessage}"
                : "Last sync failed for this file";
            return;
        }

        if (dbState?.Status == SyncStatus.Conflict)
        {
            node.SyncStatus = StatusConflict;
            node.StatusToolTip = "File has a sync conflict";
            return;
        }

        if (remoteReachable)
        {
            if (hasLocal && remote != null)
            {
                if (Math.Abs((local.LastModifiedUtc - remote.LastModifiedUtc).TotalSeconds) < 2 &&
                    local.Size == remote.Size)
                {
                    node.SyncStatus = StatusInSync;
                    node.StatusToolTip = "Local file matches server";
                }
                else if (local.LastModifiedUtc > remote.LastModifiedUtc)
                {
                    node.SyncStatus = StatusLocalNewer;
                    node.StatusToolTip = "Local file is newer than server";
                }
                else
                {
                    node.SyncStatus = StatusServerNewer;
                    node.StatusToolTip = "Server has a newer version";
                }
            }
            else if (hasLocal)
            {
                node.SyncStatus = StatusLocalOnly;
                node.StatusToolTip = "Exists locally; not yet uploaded to server";
            }
            else if (remote != null)
            {
                if (dbState != null && dbState.Status == SyncStatus.Synced)
                {
                    node.SyncStatus = StatusPendingDelete;
                    node.IsDeleted = true;
                    node.IsPendingDelete = true;
                    node.StatusToolTip = "Deleted locally; pending deletion on server";
                }
                else
                {
                    node.SyncStatus = StatusServerNewer;
                    node.StatusToolTip = "Exists on server; not yet downloaded locally";
                }
            }
        }
        else
        {
            // Offline / paused / disabled: compare local disk against last known sharpsync.db baseline
            if (hasLocal && dbState != null && node.ServerExists)
            {
                var baselineModified = dbState.LocalModified ?? dbState.RemoteModified;
                var baselineSize = dbState.LocalSize > 0 ? dbState.LocalSize : dbState.RemoteSize;

                if (baselineModified.HasValue &&
                    Math.Abs((local.LastModifiedUtc - baselineModified.Value).TotalSeconds) < 2 &&
                    local.Size == baselineSize)
                {
                    node.SyncStatus = StatusInSync;
                    node.StatusToolTip = "Matches last known server state";
                }
                else
                {
                    node.SyncStatus = StatusLocalNewer;
                    node.StatusToolTip = "Modified locally since last known sync";
                }
            }
            else if (hasLocal)
            {
                node.SyncStatus = StatusLocalOnly;
                node.StatusToolTip = "New local file (not in last known server state)";
            }
            else if (dbState != null)
            {
                node.SyncStatus = StatusPendingDelete;
                node.IsDeleted = true;
                node.IsPendingDelete = true;
                node.StatusToolTip = "Deleted locally since last known sync";
            }
        }
    }

    private static void ComputeRollups(IndexNode node)
    {
        if (!node.IsDirectory)
        {
            return;
        }

        var statusCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int fileCount = 0;
        int subfolderCount = 0;
        long totalSize = 0;
        int localOnlyCount = 0;
        int inSyncCount = 0;

        foreach (var child in node.Children.Values)
        {
            if (child.IsDirectory)
            {
                ComputeRollups(child);
                if (!child.IsDeleted)
                {
                    subfolderCount += 1 + child.FolderSubfolderCount;
                }
                fileCount += child.FolderFileCount;
                totalSize += child.FolderTotalSize;
                localOnlyCount += child.SubtreeLocalOnlyCount;
                inSyncCount += child.SubtreeInSyncCount;

                foreach (var (st, count) in child.SubtreeStatusCounts)
                {
                    statusCounts[st] = statusCounts.TryGetValue(st, out var cur) ? cur + count : count;
                }
            }
            else
            {
                if (!child.IsDeleted)
                {
                    fileCount++;
                    totalSize += child.LocalSize ?? child.ServerSize ?? 0;
                }

                if (!string.IsNullOrEmpty(child.SyncStatus))
                {
                    statusCounts[child.SyncStatus] = statusCounts.TryGetValue(child.SyncStatus, out var cur) ? cur + 1 : 1;
                    if (string.Equals(child.SyncStatus, StatusLocalOnly, StringComparison.OrdinalIgnoreCase))
                    {
                        localOnlyCount++;
                    }
                    else if (string.Equals(child.SyncStatus, StatusInSync, StringComparison.OrdinalIgnoreCase))
                    {
                        inSyncCount++;
                    }
                }
            }
        }

        node.FolderFileCount = fileCount;
        node.FolderSubfolderCount = subfolderCount;
        node.FolderTotalSize = totalSize;
        node.SubtreeLocalOnlyCount = localOnlyCount;
        node.SubtreeInSyncCount = inSyncCount;
        node.SubtreeStatusCounts = statusCounts;

        if (node.IsServerDeleted)
        {
            node.SyncStatus = StatusDeleted;
            node.StatusToolTip = "Soft-deleted folder on server (in Trash)";
            return;
        }

        // Rolled-up priority: Error > Conflict > Local newer > Server newer > Pending delete > Local only > In sync > Deleted
        string[] priority =
        {
            StatusError,
            StatusConflict,
            StatusLocalNewer,
            StatusServerNewer,
            StatusPendingDelete,
            StatusLocalOnly,
            StatusInSync,
            StatusDeleted
        };

        var rolledUp = string.Empty;
        foreach (var candidate in priority)
        {
            if (statusCounts.TryGetValue(candidate, out var count) && count > 0)
            {
                rolledUp = candidate;
                break;
            }
        }

        if (string.IsNullOrEmpty(rolledUp))
        {
            // Empty directory: determine its own local/server presence
            if (node.LocalExists && node.ServerExists)
            {
                rolledUp = StatusInSync;
            }
            else if (node.LocalExists)
            {
                rolledUp = StatusLocalOnly;
            }
            else if (node.ServerExists)
            {
                rolledUp = StatusServerNewer;
            }
        }

        node.SyncStatus = rolledUp;

        if (statusCounts.Count > 0)
        {
            var breakdown = string.Join(", ", priority
                .Where(p => statusCounts.TryGetValue(p, out var c) && c > 0)
                .Select(p => $"{statusCounts[p]} {p.ToLowerInvariant()}"));
            node.FolderStatusBreakdown = breakdown;
            node.StatusToolTip = breakdown;
        }
        else
        {
            node.FolderStatusBreakdown = string.Empty;
            node.StatusToolTip = string.IsNullOrEmpty(rolledUp) ? string.Empty : $"Empty folder ({rolledUp.ToLowerInvariant()})";
        }
    }

    private static IndexNode EnsurePath(IndexNode root, string relativePath, bool isDirectory)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        var currentPath = string.Empty;

        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            currentPath = string.IsNullOrEmpty(currentPath) ? part : $"{currentPath}/{part}";
            var isLeaf = i == parts.Length - 1;

            if (!current.Children.TryGetValue(part, out var next))
            {
                next = new IndexNode
                {
                    Name = part,
                    RelativePath = currentPath,
                    IsDirectory = isLeaf ? isDirectory : true
                };
                current.Children[part] = next;
            }
            else if (isLeaf && isDirectory)
            {
                next.IsDirectory = true;
            }

            current = next;
        }

        return current;
    }

    private static IndexNode EnsureDeletedSiblingPath(IndexNode root, string relativePath, bool isDirectory)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        var currentPath = string.Empty;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            var part = parts[i];
            currentPath = string.IsNullOrEmpty(currentPath) ? part : $"{currentPath}/{part}";
            if (!current.Children.TryGetValue(part, out var next))
            {
                next = new IndexNode
                {
                    Name = part,
                    RelativePath = currentPath,
                    IsDirectory = true
                };
                current.Children[part] = next;
            }
            current = next;
        }

        var leafName = parts[^1];
        var leafKey = $"{leafName}\0deleted";
        if (!current.Children.TryGetValue(leafKey, out var deletedNode))
        {
            deletedNode = new IndexNode
            {
                Name = leafName,
                RelativePath = relativePath,
                IsDirectory = isDirectory
            };
            current.Children[leafKey] = deletedNode;
        }

        return deletedNode;
    }

    private void RebuildVisibleTree(string? reselectPath = null)
    {
        if (_rootIndex == null)
        {
            RootItems = new ObservableCollection<ExplorerItemViewModel>();
            IsEmpty = IsTreeEnabled;
            EmptyStateMessage = IsTreeEnabled ? "This sync folder is empty." : EmptyStateMessage;
            return;
        }

        var query = (SearchQuery ?? string.Empty).Trim();
        var statusFilter = SelectedStatusFilter ?? "All";
        var hasActiveFilter = !string.IsNullOrEmpty(query) ||
                              !string.Equals(statusFilter, "All", StringComparison.OrdinalIgnoreCase);

        var topChildren = GetFilteredSortedChildren(_rootIndex, query, statusFilter);
        var newRoots = new ObservableCollection<ExplorerItemViewModel>();
        ExplorerItemViewModel? reselected = null;

        foreach (var child in topChildren)
        {
            var vm = CreateItemViewModel(child, query, statusFilter, hasActiveFilter, reselectPath, ref reselected);
            newRoots.Add(vm);
        }

        RootItems = newRoots;
        IsEmpty = IsTreeEnabled && RootItems.Count == 0;
        if (IsEmpty)
        {
            EmptyStateMessage = hasActiveFilter
                ? "No files or folders match the current filter."
                : "This sync folder is empty.";
        }

        if (!string.IsNullOrEmpty(reselectPath))
        {
            SelectedItem = reselected;
        }
    }

    private ExplorerItemViewModel CreateItemViewModel(
        IndexNode node,
        string query,
        string statusFilter,
        bool autoExpandForFilter,
        string? reselectPath,
        ref ExplorerItemViewModel? reselected)
    {
        var visibleChildren = node.IsDirectory
            ? GetFilteredSortedChildren(node, query, statusFilter)
            : Array.Empty<IndexNode>();

        var hasChildren = visibleChildren.Count > 0;
        var shouldExpandNow = hasChildren &&
                              (autoExpandForFilter || _expandedPaths.Contains(node.RelativePath));

        ExplorerItemViewModel? vm = null;
        vm = new ExplorerItemViewModel(
            onExpand: expandedVm =>
            {
                _expandedPaths.Add(expandedVm.RelativePath);
                MaterializeChildren(expandedVm, node, query, statusFilter);
            },
            hasLazyChildren: hasChildren && !shouldExpandNow)
        {
            Name = node.Name,
            RelativePath = node.RelativePath,
            ServerFileId = node.ServerFileId,
            IsDirectory = node.IsDirectory,
            IsDeleted = node.IsDeleted,
            IsServerDeleted = node.IsServerDeleted,
            IsPendingDelete = node.IsPendingDelete,
            SyncStatus = node.SyncStatus,
            StatusBrush = GetStatusBrush(node.SyncStatus),
            StatusToolTip = node.StatusToolTip,
            ServerVersion = node.ServerVersion,
            LocalExists = node.LocalExists,
            LocalSize = node.LocalSize,
            LocalModifiedUtc = node.LocalModifiedUtc,
            ServerExists = node.ServerExists,
            ServerSize = node.ServerSize,
            ServerModifiedUtc = node.ServerModifiedUtc,
            ServerSha256 = node.ServerSha256,
            UploadedAtUtc = node.UploadedAtUtc,
            UploadedByDeviceId = node.UploadedByDeviceId,
            ErrorMessage = node.ErrorMessage,
            FolderFileCount = node.FolderFileCount,
            FolderSubfolderCount = node.FolderSubfolderCount,
            FolderTotalSize = node.FolderTotalSize,
            FolderStatusBreakdown = node.FolderStatusBreakdown
        };

        if (!string.IsNullOrEmpty(reselectPath) &&
            string.Equals(node.RelativePath, reselectPath, StringComparison.OrdinalIgnoreCase))
        {
            reselected = vm;
        }

        if (shouldExpandNow)
        {
            foreach (var child in visibleChildren)
            {
                var childVm = CreateItemViewModel(child, query, statusFilter, autoExpandForFilter, reselectPath, ref reselected);
                vm.Children.Add(childVm);
            }
            vm.IsExpanded = true;
        }

        return vm;
    }

    private void MaterializeChildren(
        ExplorerItemViewModel parentVm,
        IndexNode parentNode,
        string query,
        string statusFilter)
    {
        parentVm.Children.Clear();
        var children = GetFilteredSortedChildren(parentNode, query, statusFilter);
        ExplorerItemViewModel? ignored = null;
        foreach (var child in children)
        {
            var childVm = CreateItemViewModel(child, query, statusFilter, autoExpandForFilter: false, reselectPath: null, ref ignored);
            parentVm.Children.Add(childVm);
        }
    }

    private static IReadOnlyList<IndexNode> GetFilteredSortedChildren(
        IndexNode parent,
        string query,
        string statusFilter)
    {
        var result = new List<IndexNode>();
        foreach (var child in parent.Children.Values)
        {
            if (MatchesFilterRecursive(child, query, statusFilter))
            {
                result.Add(child);
            }
        }

        result.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1; // Folders first
            }
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return result;
    }

    private static bool MatchesFilterRecursive(IndexNode node, string query, string statusFilter)
    {
        var matchesSelf = MatchesQuery(node, query) && MatchesStatus(node, statusFilter);
        if (!node.IsDirectory)
        {
            return matchesSelf;
        }

        // If a status filter is active, include a folder only if it has a matching descendant
        // (or is an empty folder matching the status itself when no query blocks it).
        var isStatusFiltered = !string.Equals(statusFilter, "All", StringComparison.OrdinalIgnoreCase);
        if (!isStatusFiltered && string.IsNullOrEmpty(query))
        {
            return true;
        }

        foreach (var child in node.Children.Values)
        {
            if (MatchesFilterRecursive(child, query, statusFilter))
            {
                return true;
            }
        }

        return matchesSelf && node.Children.Count == 0;
    }

    private static bool MatchesQuery(IndexNode node, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return node.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               node.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesStatus(IndexNode node, string statusFilter)
    {
        if (string.Equals(statusFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(statusFilter, "Errors", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(node.SyncStatus, StatusError, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(node.SyncStatus, statusFilter, StringComparison.OrdinalIgnoreCase);
    }

    private void CaptureExpandedPaths()
    {
        _expandedPaths.Clear();
        void Walk(IEnumerable<ExplorerItemViewModel> items)
        {
            foreach (var item in items)
            {
                if (item.IsPlaceholder || !item.IsDirectory)
                {
                    continue;
                }

                if (item.IsExpanded)
                {
                    _expandedPaths.Add(item.RelativePath);
                    Walk(item.Children);
                }
            }
        }

        Walk(RootItems);
    }

    private static string BuildSummaryText(IndexNode root)
    {
        var filesLabel = root.FolderFileCount == 1 ? "file" : "files";
        var foldersLabel = root.FolderSubfolderCount == 1 ? "folder" : "folders";
        return $"{root.FolderFileCount} {filesLabel}, {root.FolderSubfolderCount} {foldersLabel} • " +
               $"{ExplorerItemViewModel.FormatBytes(root.FolderTotalSize)} • " +
               $"{root.SubtreeLocalOnlyCount} local only • " +
               $"{root.SubtreeInSyncCount} in sync";
    }

    private static long? ParseVersion(string? etag)
    {
        if (!string.IsNullOrWhiteSpace(etag) && long.TryParse(etag, out var v))
        {
            return v;
        }
        return null;
    }

    private static IBrush GetStatusBrush(string status) => status switch
    {
        StatusInSync => InSyncBrush,
        StatusLocalNewer => LocalNewerBrush,
        StatusLocalOnly => LocalOnlyBrush,
        StatusServerNewer => ServerNewerBrush,
        StatusPendingDelete => PendingDeleteBrush,
        StatusConflict => ConflictBrush,
        StatusError => ErrorBrush,
        StatusDeleted => DeletedBrush,
        _ => NeutralBrush
    };

    private static void RunOnUi(Action action)
    {
        if (Avalonia.Application.Current == null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(action);
        }
    }

    private readonly record struct LocalFileEntry(long Size, DateTime LastModifiedUtc);

    private sealed class IndexNode
    {
        public string Name { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string? ServerFileId { get; set; }
        public bool IsDirectory { get; set; }
        public bool IsDeleted { get; set; }
        public bool IsServerDeleted { get; set; }
        public bool IsPendingDelete { get; set; }

        public bool LocalExists { get; set; }
        public long? LocalSize { get; set; }
        public DateTime? LocalModifiedUtc { get; set; }

        public bool ServerExists { get; set; }
        public long? ServerSize { get; set; }
        public DateTime? ServerModifiedUtc { get; set; }
        public long? ServerVersion { get; set; }
        public string? ServerSha256 { get; set; }
        public DateTime? UploadedAtUtc { get; set; }
        public string? UploadedByDeviceId { get; set; }
        public string? ErrorMessage { get; set; }

        public string SyncStatus { get; set; } = string.Empty;
        public string StatusToolTip { get; set; } = string.Empty;

        public int FolderFileCount { get; set; }
        public int FolderSubfolderCount { get; set; }
        public long FolderTotalSize { get; set; }
        public int SubtreeLocalOnlyCount { get; set; }
        public int SubtreeInSyncCount { get; set; }
        public string FolderStatusBreakdown { get; set; } = string.Empty;
        public Dictionary<string, int> SubtreeStatusCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, IndexNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
