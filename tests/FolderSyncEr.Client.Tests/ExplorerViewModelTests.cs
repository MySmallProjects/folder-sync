using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.App.ViewModels;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Contracts;
using Oire.SharpSync.Core;
using Oire.SharpSync.Database;
using Xunit;

namespace FolderSyncEr.Client.Tests;

public class ExplorerViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public ExplorerViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"foldersyncer-explorer-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class StubExplorerApi : IFileSyncApi
    {
        public string ServerUrl { get; set; } = "http://localhost:5000";
        public List<FileDto> RemoteFiles { get; set; } = new();
        public bool ThrowOnList { get; set; }
        public int ListCallCount { get; private set; }
        public List<(string Id, string? TargetPath)> RestoreCalls { get; } = new();
        public List<string> PurgeCalls { get; } = new();
        public int EmptyTrashCalls { get; private set; }

        public Task<ApiConnectionStatus> CheckConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new ApiConnectionStatus(true, "ok", "1.0", DateTime.UtcNow, 1, null));

        public Task<LoginResponse> LoginAsync(string username, string password, string deviceName, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<UserDto?> GetMeAsync(CancellationToken ct = default) => Task.FromResult<UserDto?>(null);

        public Task<FileListResponse> ListFilesAsync(
            long? sinceSeq = null,
            DateTime? since = null,
            bool includeDeleted = false,
            string? cursor = null,
            int limit = 1000,
            CancellationToken ct = default)
        {
            ListCallCount++;
            if (ThrowOnList)
            {
                throw new HttpRequestException("Simulated server unreachable");
            }

            var items = includeDeleted
                ? RemoteFiles.ToList()
                : RemoteFiles.Where(f => !f.IsDeleted).ToList();

            return Task.FromResult(new FileListResponse(items, null, 1, DateTime.UtcNow));
        }

        public Task<FileDto?> GetFileMetaByPathAsync(string path, CancellationToken ct = default) => Task.FromResult<FileDto?>(null);
        public Task<FileDto?> GetFileMetaByIdAsync(string id, CancellationToken ct = default) => Task.FromResult<FileDto?>(null);
        public Task<Stream> DownloadFileStreamAsync(string id, (long from, long? to)? range = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<UploadResult> UploadFileStreamAsync(string path, Stream contentStream, string? sha256Hex = null, string? ifMatchSha256 = null, string? ifNoneMatch = null, long? baseVersion = null, DateTime? lastModifiedUtc = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<FileDto> CreateDirectoryAsync(string path, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteFileAsync(string id, string? ifMatchSha256 = null, long? baseVersion = null, CancellationToken ct = default) => Task.FromResult(true);
        public Task<FileDto?> MoveFileAsync(string fromPath, string toPath, string? ifMatchSha256 = null, CancellationToken ct = default) => Task.FromResult<FileDto?>(null);
        public Task<StorageInfoDto> GetStorageInfoAsync(CancellationToken ct = default) => Task.FromResult(new StorageInfoDto(1000, 100, null));
        public Task<Stream> ExportFolderZipAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DeletedItemDto>> ListDeletedItemsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeletedItemDto>>(Array.Empty<DeletedItemDto>());
        public Task<TrashActionResult<RestoreResponse>> RestoreDeletedItemAsync(string id, string? targetPath = null, CancellationToken ct = default)
        {
            RestoreCalls.Add((id, targetPath));
            var item = RemoteFiles.FirstOrDefault(f => f.Id == id);
            var restoredPath = targetPath ?? item?.Path ?? "restored.txt";
            if (item != null)
            {
                RemoteFiles.Remove(item);
                RemoteFiles.Add(item with { Path = restoredPath, IsDeleted = false });
            }
            return Task.FromResult(new TrashActionResult<RestoreResponse>(true, false, false, new RestoreResponse(restoredPath, 1), null));
        }

        public Task<TrashActionResult<PurgeResponse>> PurgeDeletedItemAsync(string id, CancellationToken ct = default)
        {
            PurgeCalls.Add(id);
            RemoteFiles.RemoveAll(f => f.Id == id);
            return Task.FromResult(new TrashActionResult<PurgeResponse>(true, false, false, new PurgeResponse(1, 2048), null));
        }

        public Task<PurgeResponse> EmptyTrashAsync(CancellationToken ct = default)
        {
            EmptyTrashCalls++;
            var removed = RemoteFiles.RemoveAll(f => f.IsDeleted);
            return Task.FromResult(new PurgeResponse(removed, removed * 1024L));
        }
        public Task<PagedResult<ActivityLogDto>> GetLogsAsync(int page = 1, int pageSize = 50, string? action = null, string? result = null, string? path = null, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default) =>
            Task.FromResult(new PagedResult<ActivityLogDto>(Array.Empty<ActivityLogDto>(), page, pageSize, 0));
    }

    [Fact]
    public async Task UnconfiguredSyncFolder_DisablesTreeAndShowDeleted()
    {
        var api = new StubExplorerApi();
        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: null,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: null));

        await vm.RefreshAsync();

        Assert.False(vm.IsTreeEnabled);
        Assert.False(vm.CanShowDeleted);
        Assert.False(vm.ShowDeleted);
        Assert.Empty(vm.RootItems);
        Assert.Contains("No local sync folder configured", vm.EmptyStateMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EmptySyncFolder_ShowsEnabledEmptyTreeView()
    {
        var api = new StubExplorerApi();
        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: DateTime.UtcNow));

        await vm.RefreshAsync();

        Assert.True(vm.IsTreeEnabled);
        Assert.True(vm.IsEmpty);
        Assert.Empty(vm.RootItems);
        Assert.True(vm.CanShowDeleted);
        Assert.False(vm.ShowOfflineBanner);
    }

    [Fact]
    public async Task LocalTree_LazyLoadsSubfolders_RollsUpBadges_AndComputesSummary()
    {
        var docsDir = Path.Combine(_tempDir, "docs");
        Directory.CreateDirectory(docsDir);

        var syncedPath = Path.Combine(docsDir, "readme.md");
        var localOnlyPath = Path.Combine(docsDir, "draft.txt");
        File.WriteAllText(syncedPath, "hello");
        File.WriteAllText(localOnlyPath, "draft content");
        var syncedMtime = File.GetLastWriteTimeUtc(syncedPath);

        // .foldersyncer metadata folder must be excluded
        var metaDir = Path.Combine(_tempDir, ".foldersyncer");
        Directory.CreateDirectory(metaDir);
        File.WriteAllText(Path.Combine(metaDir, "sharpsync.db"), "ignored");

        var api = new StubExplorerApi
        {
            RemoteFiles =
            {
                new FileDto("1", "docs/readme.md", false, new FileInfo(syncedPath).Length, "abcdef123456", 3, syncedMtime, syncedMtime, "dev-1", false, 10)
            }
        };

        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: syncedMtime));

        await vm.RefreshAsync();

        Assert.True(vm.IsTreeEnabled);
        Assert.False(vm.IsEmpty);
        var docsNode = Assert.Single(vm.RootItems);
        Assert.Equal("docs", docsNode.Name);
        Assert.True(docsNode.IsDirectory);
        Assert.Equal(ExplorerViewModel.StatusLocalOnly, docsNode.SyncStatus);
        Assert.False(docsNode.HasVersionBadge);

        // Children should be lazy-loaded via a placeholder until expanded
        Assert.Single(docsNode.Children);
        Assert.True(docsNode.Children[0].IsPlaceholder);

        // Expanding materializes the real children
        docsNode.IsExpanded = true;
        Assert.Equal(2, docsNode.Children.Count);
        Assert.All(docsNode.Children, c => Assert.False(c.IsPlaceholder));

        var draftNode = docsNode.Children.First(c => c.Name == "draft.txt");
        var readmeNode = docsNode.Children.First(c => c.Name == "readme.md");

        Assert.Equal(ExplorerViewModel.StatusLocalOnly, draftNode.SyncStatus);
        Assert.False(draftNode.HasVersionBadge);

        Assert.Equal(ExplorerViewModel.StatusInSync, readmeNode.SyncStatus);
        Assert.True(readmeNode.HasVersionBadge);
        Assert.Equal("v3", readmeNode.VersionText);

        Assert.Contains("2 files, 1 folder", vm.SummaryText);
        Assert.Contains("1 local only", vm.SummaryText);
        Assert.Contains("1 in sync", vm.SummaryText);
    }

    [Fact]
    public async Task PausedOrDisconnected_UsesLastKnownServerState_AndDisablesShowDeleted()
    {
        var syncedPath = Path.Combine(_tempDir, "synced.txt");
        var editedPath = Path.Combine(_tempDir, "edited.txt");
        var newPath = Path.Combine(_tempDir, "new.txt");
        File.WriteAllText(syncedPath, "same");
        File.WriteAllText(editedPath, "modified content here");
        File.WriteAllText(newPath, "brand new");

        var syncedMtime = File.GetLastWriteTimeUtc(syncedPath);
        var oldMtime = DateTime.UtcNow.AddHours(-2);

        var dbStates = new List<SyncState>
        {
            new()
            {
                Path = "synced.txt",
                IsDirectory = false,
                LocalSize = new FileInfo(syncedPath).Length,
                RemoteSize = new FileInfo(syncedPath).Length,
                LocalModified = syncedMtime,
                RemoteModified = syncedMtime,
                ETag = "2",
                Status = SyncStatus.Synced
            },
            new()
            {
                Path = "edited.txt",
                IsDirectory = false,
                LocalSize = 4,
                RemoteSize = 4,
                LocalModified = oldMtime,
                RemoteModified = oldMtime,
                ETag = "5",
                Status = SyncStatus.Synced
            },
            new()
            {
                Path = "removed.txt",
                IsDirectory = false,
                LocalSize = 10,
                RemoteSize = 10,
                LocalModified = oldMtime,
                RemoteModified = oldMtime,
                ETag = "1",
                Status = SyncStatus.Synced
            }
        };

        var api = new StubExplorerApi();
        var isPaused = false;
        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: isPaused,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: oldMtime,
            ReadLastKnownStatesAsync: _ => Task.FromResult<IReadOnlyList<SyncState>>(dbStates)));

        // Start online with ShowDeleted checked
        await vm.RefreshAsync();
        vm.ShowDeleted = true;
        Assert.True(vm.CanShowDeleted);

        // Now pause account and refresh
        isPaused = true;
        await vm.RefreshAsync();

        Assert.True(vm.IsTreeEnabled);
        Assert.True(vm.ShowOfflineBanner);
        Assert.Contains("last known server state", vm.OfflineBannerText, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.CanShowDeleted);
        Assert.False(vm.ShowDeleted);
        Assert.Contains("paused", vm.ShowDeletedToolTip, StringComparison.OrdinalIgnoreCase);

        var syncedItem = vm.RootItems.First(i => i.Name == "synced.txt");
        var editedItem = vm.RootItems.First(i => i.Name == "edited.txt");
        var newItem = vm.RootItems.First(i => i.Name == "new.txt");
        var removedItem = vm.RootItems.First(i => i.Name == "removed.txt");

        Assert.Equal(ExplorerViewModel.StatusInSync, syncedItem.SyncStatus);
        Assert.Equal("v2", syncedItem.VersionText);

        Assert.Equal(ExplorerViewModel.StatusLocalNewer, editedItem.SyncStatus);
        Assert.Equal("v5", editedItem.VersionText);

        Assert.Equal(ExplorerViewModel.StatusLocalOnly, newItem.SyncStatus);

        Assert.Equal(ExplorerViewModel.StatusPendingDelete, removedItem.SyncStatus);
        Assert.True(removedItem.IsDeleted);
        Assert.Equal(TextDecorations.Strikethrough, removedItem.NameTextDecorations);
    }

    [Fact]
    public async Task ShowDeletedOnline_DisplaysStrikethroughServerTombstones()
    {
        var activePath = Path.Combine(_tempDir, "keep.txt");
        File.WriteAllText(activePath, "keep");
        var mtime = File.GetLastWriteTimeUtc(activePath);

        var api = new StubExplorerApi
        {
            RemoteFiles =
            {
                new FileDto("1", "keep.txt", false, 4, "hash1", 1, mtime, mtime, "dev-1", false, 1),
                new FileDto("2", "old.txt", false, 12, "hash2", 4, mtime, mtime, "dev-1", true, 2)
            }
        };

        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: mtime));

        await vm.RefreshAsync();
        Assert.DoesNotContain(vm.RootItems, i => i.Name == "old.txt");

        vm.ShowDeleted = true;
        await vm.RefreshAsync();

        var deletedItem = vm.RootItems.FirstOrDefault(i => i.Name == "old.txt");
        Assert.NotNull(deletedItem);
        Assert.True(deletedItem!.IsDeleted);
        Assert.True(deletedItem.IsServerDeleted);
        Assert.Equal(ExplorerViewModel.StatusDeleted, deletedItem.SyncStatus);
        Assert.Equal("v4", deletedItem.VersionText);
        Assert.Equal(TextDecorations.Strikethrough, deletedItem.NameTextDecorations);
    }

    [Fact]
    public async Task StatusFilter_AndInspectorPanel_WorkCorrectly()
    {
        var subDir = Path.Combine(_tempDir, "sub");
        Directory.CreateDirectory(subDir);
        var syncedPath = Path.Combine(subDir, "a.txt");
        var localOnlyPath = Path.Combine(subDir, "b.txt");
        File.WriteAllText(syncedPath, "a");
        File.WriteAllText(localOnlyPath, "b");
        var mtime = File.GetLastWriteTimeUtc(syncedPath);

        var api = new StubExplorerApi
        {
            RemoteFiles =
            {
                new FileDto("1", "sub/a.txt", false, 1, "h1", 1, mtime, mtime, "dev-1", false, 1)
            }
        };

        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: mtime));

        await vm.RefreshAsync();

        // Filter to Local only -> sub folder auto-expands and only shows b.txt
        vm.SelectedStatusFilter = ExplorerViewModel.StatusLocalOnly;
        var subNode = Assert.Single(vm.RootItems);
        Assert.True(subNode.IsExpanded);
        var onlyChild = Assert.Single(subNode.Children);
        Assert.Equal("b.txt", onlyChild.Name);

        // Selecting an item opens the inspector; CloseInspectorCommand closes it
        Assert.False(vm.IsInspectorOpen);
        vm.SelectedItem = onlyChild;
        Assert.True(vm.IsInspectorOpen);

        vm.CloseInspectorCommand.Execute(null);
        Assert.False(vm.IsInspectorOpen);
        Assert.Null(vm.SelectedItem);
    }

    [Fact]
    public async Task TrashActions_RestoreWithCollision_Purge_AndContextualEmptyTrash_WorkInExplorer()
    {
        // Active local file shares the same path as a server-deleted tombstone
        var activePath = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(activePath, "new local notes");
        var mtime = File.GetLastWriteTimeUtc(activePath);

        var api = new StubExplorerApi
        {
            RemoteFiles =
            {
                new FileDto("active-1", "notes.txt", false, new FileInfo(activePath).Length, "h1", 2, mtime, mtime, "dev-1", false, 2),
                new FileDto("del-1", "notes.txt", false, 100, "h0", 1, mtime.AddMinutes(-10), mtime.AddMinutes(-10), "dev-1", true, 1),
                new FileDto("del-2", "old-report.pdf", false, 2048, "h2", 3, mtime.AddMinutes(-5), mtime.AddMinutes(-5), "dev-1", true, 3),
                new FileDto("del-3", "extra.txt", false, 512, "h3", 1, mtime.AddMinutes(-3), mtime.AddMinutes(-3), "dev-1", true, 4)
            }
        };

        var syncCalls = 0;
        var activities = new ClientActivityService();
        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: mtime,
            RequestSyncAsync: () => { syncCalls++; return Task.CompletedTask; },
            ActivityService: activities,
            AccountId: "acc-1",
            AccountLabel: "Work"));

        // 1. ShowDeleted unchecked -> Empty Trash button hidden
        await vm.RefreshAsync();
        Assert.False(vm.ShowEmptyTrashButton);
        Assert.False(vm.CanEmptyTrash);

        // 2. Check ShowDeleted -> Empty Trash button visible & enabled; colliding deleted tombstone appears alongside active file
        vm.ShowDeleted = true;
        await vm.RefreshAsync();
        Assert.True(vm.ShowEmptyTrashButton);
        Assert.True(vm.CanEmptyTrash);
        Assert.Equal(3, vm.ServerDeletedCount);

        var deletedNotes = vm.RootItems.FirstOrDefault(i => i.Name == "notes.txt" && i.IsServerDeleted);
        Assert.NotNull(deletedNotes);
        Assert.True(deletedNotes!.CanRestoreOrPurge);

        // 3. Restore colliding tombstone -> restored as a dated copy + triggers sync + logs activity
        vm.SelectedItem = deletedNotes;
        await vm.RestoreSelectedItemCommand.ExecuteAsync(null);

        Assert.Single(api.RestoreCalls);
        Assert.Equal("del-1", api.RestoreCalls[0].Id);
        Assert.NotNull(api.RestoreCalls[0].TargetPath);
        Assert.Contains("(restored ", api.RestoreCalls[0].TargetPath!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".txt", api.RestoreCalls[0].TargetPath!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, syncCalls);
        Assert.True(vm.HasStatusMessage);
        Assert.False(vm.IsStatusError);
        Assert.Contains(activities.GetActivities(), a => a.Activity.StartsWith("Restored ", StringComparison.Ordinal));

        // 4. Delete forever (Purge) with confirmation banner
        var oldReport = vm.RootItems.First(i => i.Name == "old-report.pdf" && i.IsServerDeleted);
        vm.SelectedItem = oldReport;
        vm.RequestPurgeSelectedItemCommand.Execute(null);
        Assert.True(vm.IsConfirmVisible);
        Assert.Equal("Delete forever?", vm.ConfirmTitle);

        await vm.ConfirmYesCommand.ExecuteAsync(null);
        Assert.False(vm.IsConfirmVisible);
        Assert.Single(api.PurgeCalls);
        Assert.Equal("del-2", api.PurgeCalls[0]);
        Assert.False(vm.IsInspectorOpen);
        Assert.Equal(1, vm.ServerDeletedCount);

        // 5. Empty Trash with confirmation banner
        vm.RequestEmptyTrashCommand.Execute(null);
        Assert.True(vm.IsConfirmVisible);
        Assert.Equal("Empty trash?", vm.ConfirmTitle);

        await vm.ConfirmYesCommand.ExecuteAsync(null);
        Assert.Equal(1, api.EmptyTrashCalls);
        Assert.Equal(0, vm.ServerDeletedCount);
        Assert.False(vm.CanEmptyTrash);
        Assert.Contains(activities.GetActivities(), a => a.Activity == "Trash emptied");
    }

    [Fact]
    public async Task StatusMessage_AutoDismissesAfterDelay()
    {
        var mtime = DateTime.UtcNow;
        var api = new StubExplorerApi
        {
            RemoteFiles =
            {
                new FileDto("del-1", "gone.txt", false, 10, "h1", 1, mtime, mtime, "dev-1", true, 1)
            }
        };

        var vm = new ExplorerViewModel(() => new ExplorerAccountContext(
            Api: api,
            SyncFolderPath: _tempDir,
            IsEnabled: true,
            IsPaused: false,
            IsConnected: true,
            IsLoggedIn: true,
            LastSuccessfulSyncUtc: mtime))
        {
            StatusAutoDismissDelay = TimeSpan.FromMilliseconds(80)
        };

        vm.ShowDeleted = true;
        await vm.RefreshAsync();

        vm.SelectedItem = Assert.Single(vm.RootItems);
        await vm.RestoreSelectedItemCommand.ExecuteAsync(null);

        Assert.True(vm.HasStatusMessage);

        await Task.Delay(250);
        Assert.False(vm.HasStatusMessage);
        Assert.Equal(string.Empty, vm.StatusMessage);
    }

    [Fact]
    public async Task Settings_ShowExplorerTab_DefaultsTrue_AndPersists()
    {
        var settingsPath = Path.Combine(_tempDir, "settings.json");
        var manager = new ClientSettingsManager(settingsPath);
        var api = new StubExplorerApi();

        var vm = new SettingsViewModel(
            api,
            new StubSecretStore(),
            manager,
            () => _tempDir,
            _ => Task.CompletedTask,
            _ => { });

        Assert.True(vm.ShowExplorerTab);

        vm.IsInitialized = true;
        vm.ShowExplorerTab = false;
        await vm.PersistCurrentSettingsAsync();

        var loaded = await manager.LoadSettingsAsync();
        Assert.NotNull(loaded);
        Assert.False(loaded!.ShowExplorerTab);
    }

    private sealed class StubSecretStore : ISecretStore
    {
        public SecretStoreType StoreType => SecretStoreType.EncryptedFileFallback;
        public string Description => "Stub";
        public bool IsInsecureFallback => false;
        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetSecretAsync(string key, string secret, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSecretAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }
}
