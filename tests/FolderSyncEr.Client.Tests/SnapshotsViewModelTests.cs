using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.App.ViewModels;
using FolderSyncEr.Contracts;

namespace FolderSyncEr.Client.Tests;

public class SnapshotsViewModelTests
{
    private sealed class FakeSnapshotApi : IFileSyncApi
    {
        public string ServerUrl { get; set; } = "http://localhost:5000";
        public List<SnapshotFolderDto> Folders { get; } = new();
        public Dictionary<string, List<SnapshotDto>> SnapshotsByFolder { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SnapshotRestorePreviewDto? NextPreview { get; set; }
        public bool RestoreCalled { get; private set; }
        public bool DeleteCalled { get; private set; }
        public bool DeleteAllCalled { get; private set; }
        public string? LastCreatedName { get; private set; }

        public Task<IReadOnlyList<SnapshotFolderDto>> ListSnapshotFoldersAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SnapshotFolderDto>>(Folders.ToList());

        public Task<IReadOnlyList<SnapshotDto>> ListFolderSnapshotsAsync(string folderPath, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SnapshotDto>>(
                SnapshotsByFolder.TryGetValue(folderPath, out var list) ? list.ToList() : new List<SnapshotDto>());

        public Task<SnapshotActionResult<SnapshotDto>> CreateSnapshotAsync(string folderPath, string name, CancellationToken ct = default)
        {
            LastCreatedName = name;
            var dto = new SnapshotDto("snap-new", folderPath, name, 1, 2, 0, 1024, 0, DateTime.UtcNow, "dev-1", "TestPC");
            if (!SnapshotsByFolder.TryGetValue(folderPath, out var list))
            {
                list = new List<SnapshotDto>();
                SnapshotsByFolder[folderPath] = list;
            }
            list.Insert(0, dto);
            return Task.FromResult(new SnapshotActionResult<SnapshotDto>(true, false, dto, null));
        }

        public Task<SnapshotActionResult<SnapshotRestorePreviewDto>> GetSnapshotRestorePreviewAsync(string snapshotId, CancellationToken ct = default)
            => Task.FromResult(new SnapshotActionResult<SnapshotRestorePreviewDto>(true, false, NextPreview, null));

        public Task<SnapshotActionResult<SnapshotRestoreResultDto>> RestoreSnapshotAsync(string snapshotId, CancellationToken ct = default)
        {
            RestoreCalled = true;
            return Task.FromResult(new SnapshotActionResult<SnapshotRestoreResultDto>(
                true, false, new SnapshotRestoreResultDto(snapshotId, "Projects", 2, 1, 2, 512), null));
        }

        public Task<SnapshotActionResult<DeleteSnapshotsResultDto>> DeleteSnapshotAsync(string snapshotId, CancellationToken ct = default)
        {
            DeleteCalled = true;
            return Task.FromResult(new SnapshotActionResult<DeleteSnapshotsResultDto>(
                true, false, new DeleteSnapshotsResultDto(1, 256), null));
        }

        public Task<SnapshotActionResult<DeleteSnapshotsResultDto>> DeleteAllSnapshotsAsync(string folderPath, CancellationToken ct = default)
        {
            DeleteAllCalled = true;
            return Task.FromResult(new SnapshotActionResult<DeleteSnapshotsResultDto>(
                true, false, new DeleteSnapshotsResultDto(2, 512), null));
        }

        // Unused interface members
        public Task<ApiConnectionStatus> CheckConnectionAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<LoginResponse> LoginAsync(string username, string password, string deviceName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task LogoutAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<UserDto?> GetMeAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<FileListResponse> ListFilesAsync(long? sinceSeq = null, DateTime? since = null, bool includeDeleted = false, string? cursor = null, int limit = 1000, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<FileDto?> GetFileMetaByPathAsync(string path, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<FileDto?> GetFileMetaByIdAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Stream> DownloadFileStreamAsync(string id, (long from, long? to)? range = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<UploadResult> UploadFileStreamAsync(string path, Stream contentStream, string? sha256Hex = null, string? ifMatchSha256 = null, string? ifNoneMatch = null, long? baseVersion = null, DateTime? lastModifiedUtc = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<FileDto> CreateDirectoryAsync(string path, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteFileAsync(string id, string? ifMatchSha256 = null, long? baseVersion = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<FileDto?> MoveFileAsync(string fromPath, string toPath, string? ifMatchSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<StorageInfoDto> GetStorageInfoAsync(CancellationToken ct = default) => Task.FromResult(new StorageInfoDto(1000, 100, 500, 60, 40, 0));
        public Task<Stream> ExportFolderZipAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DeletedItemDto>> ListDeletedItemsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<TrashActionResult<RestoreResponse>> RestoreDeletedItemAsync(string id, string? targetPath = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<TrashActionResult<PurgeResponse>> PurgeDeletedItemAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PurgeResponse> EmptyTrashAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PagedResult<ActivityLogDto>> GetLogsAsync(int page = 1, int pageSize = 50, string? action = null, string? result = null, string? path = null, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Fact]
    public void OfflineOrDisabledAccount_DisablesSnapshotsTab()
    {
        var api = new FakeSnapshotApi();
        var vm = new SnapshotsViewModel(() => new SnapshotAccountContext(
            Api: api, IsEnabled: false, IsConnected: true, IsLoggedIn: true, IsSyncedWithServer: true, IsSynchronizing: false));
        vm.UpdateAvailabilityFromContext();
        Assert.False(vm.IsTabAvailable);

        var vmOffline = new SnapshotsViewModel(() => new SnapshotAccountContext(
            Api: api, IsEnabled: true, IsConnected: false, IsLoggedIn: true, IsSyncedWithServer: true, IsSynchronizing: false));
        vmOffline.UpdateAvailabilityFromContext();
        Assert.False(vmOffline.IsTabAvailable);
    }

    [Fact]
    public async Task UnsyncedState_ShowsGuardBannerAndDisablesTakeSnapshotAndRestore()
    {
        var api = new FakeSnapshotApi();
        api.Folders.Add(new SnapshotFolderDto("Projects", 1, 1024, false, DateTime.UtcNow));
        api.SnapshotsByFolder["Projects"] = new List<SnapshotDto>
        {
            new("s1", "Projects", "S1", 1, 3, 1, 2048, 1024, DateTime.UtcNow, "dev-1", "PC")
        };

        var vm = new SnapshotsViewModel(() => new SnapshotAccountContext(
            Api: api, IsEnabled: true, IsConnected: true, IsLoggedIn: true, IsSyncedWithServer: false, IsSynchronizing: false));

        await vm.RefreshAsync();
        vm.SelectedFolder = vm.Folders[0];
        await vm.LoadSnapshotsForSelectedFolderAsync();
        vm.SelectedSnapshot = vm.Snapshots[0];

        Assert.True(vm.IsTabAvailable);
        Assert.True(vm.ShowNotSyncedBanner);
        Assert.False(vm.CanTakeSnapshot);
        Assert.False(vm.CanRestoreSelected);
        Assert.True(vm.CanDeleteOrExportSelected); // Delete/export still allowed when online
    }

    [Fact]
    public async Task CreateSnapshot_ValidatesMaxNameLength_AndCreatesWhenValid()
    {
        var api = new FakeSnapshotApi();
        api.Folders.Add(new SnapshotFolderDto("Projects", 0, 0, false, null));
        var quotaRefreshed = false;

        var vm = new SnapshotsViewModel(() => new SnapshotAccountContext(
            Api: api, IsEnabled: true, IsConnected: true, IsLoggedIn: true, IsSyncedWithServer: true, IsSynchronizing: false,
            RefreshStorageQuotaAsync: () => { quotaRefreshed = true; return Task.CompletedTask; }));

        await vm.RefreshAsync();
        vm.SelectedFolder = vm.Folders[0];
        vm.BeginCreateSnapshot();
        Assert.True(vm.IsCreatePromptVisible);
        Assert.False(string.IsNullOrWhiteSpace(vm.NewSnapshotName)); // Pre-filled default

        // Over 100 chars rejected
        vm.NewSnapshotName = new string('x', 101);
        await vm.ConfirmCreateSnapshotAsync();
        Assert.True(vm.IsStatusError);
        Assert.Null(api.LastCreatedName);

        // Valid name succeeds
        vm.NewSnapshotName = "Release 1.0";
        await vm.ConfirmCreateSnapshotAsync();
        Assert.False(vm.IsStatusError);
        Assert.Equal("Release 1.0", api.LastCreatedName);
        Assert.True(quotaRefreshed);
    }

    [Fact]
    public async Task RestoreSnapshot_ShowsNewerSnapshotsWarning_AndTriggersSyncOnConfirm()
    {
        var api = new FakeSnapshotApi();
        api.Folders.Add(new SnapshotFolderDto("Projects", 3, 4096, false, DateTime.UtcNow));
        api.SnapshotsByFolder["Projects"] = new List<SnapshotDto>
        {
            new("s1", "Projects", "S1", 1, 3, 1, 2048, 1024, DateTime.UtcNow, "dev-1", "PC")
        };
        api.NextPreview = new SnapshotRestorePreviewDto("s1", "S1", "Projects", new[] { "S2", "S3" }, 2, 1, 1);

        var syncTriggered = false;
        var vm = new SnapshotsViewModel(() => new SnapshotAccountContext(
            Api: api, IsEnabled: true, IsConnected: true, IsLoggedIn: true, IsSyncedWithServer: true, IsSynchronizing: false,
            RequestSyncAsync: () => { syncTriggered = true; return Task.CompletedTask; }));

        await vm.RefreshAsync();
        vm.SelectedFolder = vm.Folders[0];
        await vm.LoadSnapshotsForSelectedFolderAsync();
        vm.SelectedSnapshot = vm.Snapshots[0];

        await vm.RequestRestoreSelectedAsync();
        Assert.True(vm.IsConfirmVisible);
        Assert.Contains("S2, S3", vm.ConfirmMessage);

        await vm.ConfirmDialogAcceptAsync();
        Assert.True(api.RestoreCalled);
        Assert.True(syncTriggered);
    }
}
