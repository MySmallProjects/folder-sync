using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.App.ViewModels;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FolderSyncEr.Client.Tests;

public class MultiAccountTests : IDisposable
{
    private readonly string _tempRoot;

    public MultiAccountTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"FolderSyncEr_MultiAcct_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
        public SecretStoreType StoreType => SecretStoreType.EncryptedFileFallback;
        public bool IsInsecureFallback => false;
        public string Description => "In-memory test store";

        public Task<string?> GetSecretAsync(string key, CancellationToken ct = default)
            => Task.FromResult(_map.TryGetValue(key, out var val) ? val : null);

        public Task SetSecretAsync(string key, string secret, CancellationToken ct = default)
        {
            _map[key] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteSecretAsync(string key, CancellationToken ct = default)
        {
            _map.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class StubNetworkConnectivity : INetworkConnectivityService
    {
        public bool IsNetworkAvailable => true;
        public bool CheckNetworkAvailable() => true;
        public event EventHandler<bool>? ConnectivityChanged { add { } remove { } }
        public event EventHandler? AddressOrRouteChanged { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class StubApi : IFileSyncApi
    {
        public string ServerUrl { get; set; }
        public List<FileDto> Files { get; } = new();
        public List<ActivityLogDto> Logs { get; } = new();
        public int ListFilesCallCount { get; private set; }

        public StubApi(string serverUrl)
        {
            ServerUrl = serverUrl;
        }

        public Task<ApiConnectionStatus> CheckConnectionAsync(CancellationToken ct = default)
            => Task.FromResult(new ApiConnectionStatus(true, "Healthy", "1.0", DateTime.UtcNow, 4, null));

        public Task<LoginResponse> LoginAsync(string username, string password, string deviceName, CancellationToken ct = default)
            => Task.FromResult(new LoginResponse("access", DateTime.UtcNow.AddHours(1), "refresh", DateTime.UtcNow.AddDays(7),
                new UserDto(1, username, "User", DateTime.UtcNow, null)));

        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<UserDto?> GetMeAsync(CancellationToken ct = default) => Task.FromResult<UserDto?>(null);
        public Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeviceDto>>(Array.Empty<DeviceDto>());
        public Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken ct = default) => Task.FromResult(true);

        public Task<FileListResponse> ListFilesAsync(long? sinceSeq = null, DateTime? since = null, bool includeDeleted = false, string? cursor = null, int limit = 1000, CancellationToken ct = default)
        {
            ListFilesCallCount++;
            return Task.FromResult(new FileListResponse(Files.ToList(), null, Files.Count, DateTime.UtcNow));
        }

        public Task<FileDto?> GetFileMetaByPathAsync(string path, CancellationToken ct = default) => Task.FromResult<FileDto?>(null);
        public Task<FileDto?> GetFileMetaByIdAsync(string id, CancellationToken ct = default) => Task.FromResult<FileDto?>(null);
        public Task<Stream> DownloadFileStreamAsync(string id, (long from, long? to)? range = null, CancellationToken ct = default) => Task.FromResult<Stream>(new MemoryStream());
        public Task<UploadResult> UploadFileStreamAsync(string path, Stream contentStream, string? sha256Hex = null, string? ifMatchSha256 = null, string? ifNoneMatch = null, long? baseVersion = null, DateTime? lastModifiedUtc = null, CancellationToken ct = default)
            => Task.FromResult(new UploadResult(true, false, false, new FileDto(Guid.NewGuid().ToString("N"), path, false, 0, sha256Hex ?? "", 1, DateTime.UtcNow, DateTime.UtcNow, "dev", false, 1), null, null));
        public Task<FileDto> CreateDirectoryAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new FileDto(Guid.NewGuid().ToString("N"), path, true, 0, "", 1, DateTime.UtcNow, DateTime.UtcNow, "dev", false, 1));
        public Task<bool> DeleteFileAsync(string id, string? ifMatchSha256 = null, long? baseVersion = null, CancellationToken ct = default) => Task.FromResult(true);
        public Task<FileDto?> MoveFileAsync(string fromPath, string toPath, string? ifMatchSha256 = null, CancellationToken ct = default) => Task.FromResult<FileDto?>(null);
        public Task<StorageInfoDto> GetStorageInfoAsync(CancellationToken ct = default) => Task.FromResult(new StorageInfoDto(0, 0, 1000));
        public Task<Stream> ExportFolderZipAsync(CancellationToken ct = default) => Task.FromResult<Stream>(new MemoryStream());
        public Task<IReadOnlyList<DeletedItemDto>> ListDeletedItemsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeletedItemDto>>(Array.Empty<DeletedItemDto>());
        public Task<TrashActionResult<RestoreResponse>> RestoreDeletedItemAsync(string id, string? targetPath = null, CancellationToken ct = default) => Task.FromResult(new TrashActionResult<RestoreResponse>(false, false, true, null, "Not found"));
        public Task<TrashActionResult<PurgeResponse>> PurgeDeletedItemAsync(string id, CancellationToken ct = default) => Task.FromResult(new TrashActionResult<PurgeResponse>(false, false, true, null, "Not found"));
        public Task<PurgeResponse> EmptyTrashAsync(CancellationToken ct = default) => Task.FromResult(new PurgeResponse(0, 0));

        public Task<PagedResult<ActivityLogDto>> GetLogsAsync(int page = 1, int pageSize = 50, string? action = null, string? result = null, string? path = null, DateTime? fromUtc = null, DateTime? toUtc = null, CancellationToken ct = default)
        {
            return Task.FromResult(new PagedResult<ActivityLogDto>(Logs.ToList(), page, pageSize, Logs.Count));
        }
    }

    private sealed class StubAccountApiFactory : IAccountApiFactory
    {
        private readonly ISecretStore _secretStore;
        public Dictionary<string, StubApi> CreatedApis { get; } = new(StringComparer.OrdinalIgnoreCase);

        public StubAccountApiFactory(ISecretStore secretStore)
        {
            _secretStore = secretStore;
        }

        public AccountApiBundle Create(string accountId, string serverUrl, Func<bool> allowUntrustedCertificates, ILoggerFactory? loggerFactory = null)
        {
            var tokenManager = new AuthTokenManager(_secretStore, (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<AuthTokenManager>(), accountId);
            var api = new StubApi(serverUrl);
            CreatedApis[accountId] = api;
            return new AccountApiBundle(tokenManager, api);
        }
    }

    [Fact]
    public void ClientSettings_EnsureAccountsMigrated_MigratesLegacySingleAccount()
    {
        var settings = new ClientSettings
        {
            ServerUrl = "http://folder.lan",
            SyncFolderPath = "/home/user/testFolderSyncEr/remote/ice",
            AllowUntrustedCertificates = true
        };

        var changed = settings.EnsureAccountsMigrated();

        Assert.True(changed);
        Assert.Single(settings.Accounts);
        Assert.Equal(AccountConfig.DefaultLegacyAccountId, settings.Accounts[0].Id);
        Assert.Equal("http://folder.lan", settings.Accounts[0].ServerUrl);
        Assert.Equal("/home/user/testFolderSyncEr/remote/ice", settings.Accounts[0].SyncFolderPath);
        Assert.True(settings.Accounts[0].AllowUntrustedCertificates);
        Assert.Equal(AccountConfig.DefaultLegacyAccountId, settings.SelectedAccountId);
    }

    [Fact]
    public void AccountPathValidator_DetectsIdenticalAndNestedFolders_AllowsSiblings()
    {
        var localIce = Path.Combine(_tempRoot, "local", "ice");
        var remoteIce = Path.Combine(_tempRoot, "remote", "ice");
        var childIce = Path.Combine(localIce, "subdir");

        Assert.True(AccountPathValidator.HasOverlap(localIce, localIce));
        Assert.True(AccountPathValidator.HasOverlap(localIce, childIce));
        Assert.True(AccountPathValidator.HasOverlap(childIce, localIce));
        Assert.False(AccountPathValidator.HasOverlap(localIce, remoteIce));
    }

    [Fact]
    public async Task AuthTokenManager_IsolatesSessionsPerAccount_AndMigratesLegacyDefault()
    {
        var store = new InMemorySecretStore();

        // Seed legacy single-account session
        var legacyMgr = new AuthTokenManager(store, NullLogger<AuthTokenManager>.Instance);
        await legacyMgr.SaveSessionAsync(new AuthSession
        {
            ServerUrl = "http://localhost:5000",
            Username = "ice-local",
            AccessToken = "tok-local",
            AccessTokenExpiresUtc = DateTime.UtcNow.AddHours(1),
            RefreshToken = "ref-local",
            RefreshTokenExpiresUtc = DateTime.UtcNow.AddDays(7)
        });

        // Default account migrates legacy session
        var defaultMgr = new AuthTokenManager(store, NullLogger<AuthTokenManager>.Instance, AccountConfig.DefaultLegacyAccountId);
        var migrated = await defaultMgr.GetSessionAsync();
        Assert.NotNull(migrated);
        Assert.Equal("ice-local", migrated.Username);

        // Second account has completely isolated session
        var remoteMgr = new AuthTokenManager(store, NullLogger<AuthTokenManager>.Instance, "remote-1");
        Assert.Null(await remoteMgr.GetSessionAsync());

        await remoteMgr.SaveSessionAsync(new AuthSession
        {
            ServerUrl = "http://folder.lan",
            Username = "ice-remote",
            AccessToken = "tok-remote",
            AccessTokenExpiresUtc = DateTime.UtcNow.AddHours(1),
            RefreshToken = "ref-remote",
            RefreshTokenExpiresUtc = DateTime.UtcNow.AddDays(7)
        });

        var loadedDefault = await defaultMgr.GetSessionAsync();
        var loadedRemote = await remoteMgr.GetSessionAsync();
        Assert.Equal("ice-local", loadedDefault?.Username);
        Assert.Equal("ice-remote", loadedRemote?.Username);
    }

    [Fact]
    public void ActivitiesViewModel_FiltersByAccount_AndDoesNotCollapseAcrossDifferentAccounts()
    {
        var actFile = Path.Combine(_tempRoot, "activities.json");
        using var service = new ClientActivityService(actFile);

        service.LogActivity("Sync successful (1 item)", "Sync", accountId: "acct-local", accountLabel: "localhost:5000");
        service.LogActivity("Sync successful (1 item)", "Sync", accountId: "acct-remote", accountLabel: "folder.lan");
        service.LogActivity("Sync successful (1 item)", "Sync", accountId: "acct-remote", accountLabel: "folder.lan");

        var all = service.GetActivities();
        Assert.Equal(2, all.Count); // remote collapsed x2, local stayed separate
        Assert.Equal(2, all[0].RepeatCount);
        Assert.Equal("acct-remote", all[0].AccountId);
        Assert.Equal(1, all[1].RepeatCount);
        Assert.Equal("acct-local", all[1].AccountId);

        var vm = new ActivitiesViewModel(service);
        vm.SyncAccountFilters(new[] { ("acct-local", "localhost:5000"), ("acct-remote", "folder.lan") });

        Assert.Equal(2, vm.FilteredActivities.Count);

        vm.SelectedAccountFilter = vm.AccountFilters.First(f => f.AccountId == "acct-local");
        Assert.Single(vm.FilteredActivities);
        Assert.Equal("localhost:5000", vm.FilteredActivities[0].AccountLabel);

        vm.SelectedAccountFilter = vm.AccountFilters.First(f => f.AccountId == "acct-remote");
        Assert.Single(vm.FilteredActivities);
        Assert.Equal("folder.lan", vm.FilteredActivities[0].AccountLabel);
    }

    [Fact]
    public async Task LogsViewModel_MergesMultipleServers_AndFiltersByServer()
    {
        var apiLocal = new StubApi("http://localhost:5000");
        var apiRemote = new StubApi("http://folder.lan");

        var t1 = DateTime.UtcNow.AddMinutes(-5);
        var t2 = DateTime.UtcNow.AddMinutes(-1);
        apiLocal.Logs.Add(new ActivityLogDto(1, t1, 1, "dev1", "Upload", "local.txt", "Success", "ok", "c1"));
        apiRemote.Logs.Add(new ActivityLogDto(2, t2, 1, "dev1", "Download", "remote.txt", "Success", "ok", "c2"));

        var sources = new[]
        {
            new ServerLogSource("acct-local", "localhost:5000", apiLocal, true, true),
            new ServerLogSource("acct-remote", "folder.lan", apiRemote, true, true)
        };

        using var vm = new LogsViewModel(() => sources);
        vm.SyncAccountFilters(new[] { ("acct-local", "localhost:5000"), ("acct-remote", "folder.lan") });

        await vm.RefreshAsync();
        Assert.Equal(2, vm.Logs.Count);
        Assert.Equal("folder.lan", vm.Logs[0].AccountLabel); // newer first
        Assert.Equal("localhost:5000", vm.Logs[1].AccountLabel);

        vm.SelectedAccountFilter = vm.AccountFilters.First(f => f.AccountId == "acct-local");
        await vm.RefreshAsync();
        Assert.Single(vm.Logs);
        Assert.Equal("local.txt", vm.Logs[0].Path);
    }

    [Fact]
    public async Task ConflictPromptViewModel_QueuesConcurrentAccountPromptsSequentially()
    {
        var vm = new ConflictPromptViewModel();
        var prompt1 = new ConflictPromptInfo("a.txt", 10, DateTime.UtcNow, "h1", 20, DateTime.UtcNow, "h2", "DevA");
        var prompt2 = new ConflictPromptInfo("b.txt", 30, DateTime.UtcNow, "h3", 40, DateTime.UtcNow, "h4", "DevB");

        var task1 = vm.RequestResolutionAsync(prompt1, "localhost:5000", CancellationToken.None);
        var task2 = vm.RequestResolutionAsync(prompt2, "folder.lan", CancellationToken.None);

        // Wait briefly for task1 to acquire the semaphore and display
        await Task.Delay(30);
        Assert.True(vm.IsVisible);
        Assert.Equal("a.txt", vm.FilePath);
        Assert.Equal("localhost:5000", vm.AccountLabel);

        vm.KeepLocalCommand.Execute(null);
        Assert.Equal(ConflictResolutionChoice.KeepLocal, await task1);

        // Now task2 should be shown
        await Task.Delay(30);
        Assert.True(vm.IsVisible);
        Assert.Equal("b.txt", vm.FilePath);
        Assert.Equal("folder.lan", vm.AccountLabel);

        vm.KeepBothCommand.Execute(null);
        Assert.Equal(ConflictResolutionChoice.KeepBoth, await task2);
        Assert.False(vm.IsVisible);
    }

    [Fact]
    public async Task MainWindowViewModel_LoadsTwoAccounts_SyncsAllActive_AndValidatesFolderOverlap()
    {
        var localFolder = Path.Combine(_tempRoot, "local", "ice");
        var remoteFolder = Path.Combine(_tempRoot, "remote", "ice");
        Directory.CreateDirectory(localFolder);
        Directory.CreateDirectory(remoteFolder);
        await File.WriteAllTextAsync(Path.Combine(localFolder, "notes.txt"), "Local notes");
        await File.WriteAllTextAsync(Path.Combine(remoteFolder, "notes.txt"), "Remote notes");

        var settingsFile = Path.Combine(_tempRoot, "settings.json");
        var actFile = Path.Combine(_tempRoot, "activities.json");
        var logsRoot = Path.Combine(_tempRoot, "Logs");
        var settingsManager = new ClientSettingsManager(settingsFile);
        await settingsManager.SaveSettingsAsync(new ClientSettings
        {
            Accounts = new List<AccountConfig>
            {
                new() { Id = "acct-local", Name = "Local", ServerUrl = "http://localhost:5000", SyncFolderPath = localFolder, IsEnabled = true },
                new() { Id = "acct-remote", Name = "Remote", ServerUrl = "http://folder.lan", SyncFolderPath = remoteFolder, IsEnabled = true }
            },
            SelectedAccountId = "acct-local"
        });

        var secretStore = new InMemorySecretStore();
        // Pre-seed valid sessions for both accounts
        var tm1 = new AuthTokenManager(secretStore, NullLogger<AuthTokenManager>.Instance, "acct-local");
        await tm1.SaveSessionAsync(new AuthSession
        {
            ServerUrl = "http://localhost:5000",
            DeviceId = "dev-1",
            Username = "ice",
            Role = "User",
            AccessToken = "a1",
            AccessTokenExpiresUtc = DateTime.UtcNow.AddHours(1),
            RefreshToken = "r1",
            RefreshTokenExpiresUtc = DateTime.UtcNow.AddDays(7)
        });
        var tm2 = new AuthTokenManager(secretStore, NullLogger<AuthTokenManager>.Instance, "acct-remote");
        await tm2.SaveSessionAsync(new AuthSession
        {
            ServerUrl = "http://folder.lan",
            DeviceId = "dev-1",
            Username = "ice",
            Role = "User",
            AccessToken = "a2",
            AccessTokenExpiresUtc = DateTime.UtcNow.AddHours(1),
            RefreshToken = "r2",
            RefreshTokenExpiresUtc = DateTime.UtcNow.AddDays(7)
        });

        var factory = new StubAccountApiFactory(secretStore);
        using var activityService = new ClientActivityService(actFile);
        using var mainVm = new MainWindowViewModel(
            secretStore,
            factory,
            settingsManager,
            NullLoggerFactory.Instance,
            new StubNetworkConnectivity(),
            activityService,
            baseLogsDirectory: logsRoot);

        await mainVm.InitializeAsync();

        Assert.Equal(2, mainVm.Accounts.Count);
        Assert.Equal("acct-local", mainVm.SelectedAccount?.Id);
        Assert.Equal("Local notes", mainVm.Notes.Content);

        // Separate per-account log files
        Assert.NotEqual(mainVm.Accounts[0].CurrentLogFilePath, mainVm.Accounts[1].CurrentLogFilePath);
        Assert.StartsWith(logsRoot, mainVm.Accounts[0].CurrentLogFilePath);
        Assert.StartsWith(logsRoot, mainVm.Accounts[1].CurrentLogFilePath);

        // Switching selected account switches Notes context
        mainVm.SelectedAccount = mainVm.Accounts[1];
        await Task.Delay(50);
        Assert.Equal("Remote notes", mainVm.Notes.Content);

        // Overlap validation rejects assigning localFolder to remote account
        await mainVm.Accounts[1].Folder.SaveAndSetFolderPathAsync(localFolder);
        Assert.NotNull(mainVm.Accounts[1].Folder.ErrorMessage);
        Assert.Equal(remoteFolder, mainVm.Accounts[1].Folder.SelectedFolderPath);

        // Wait for initial startup background syncs to settle before testing explicit SyncNowAsync
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (mainVm.Accounts.Any(a => a.Coordinator?.IsSynchronizing == true) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        // Sync Now syncs BOTH active accounts
        var beforeLocal = factory.CreatedApis["acct-local"].ListFilesCallCount;
        var beforeRemote = factory.CreatedApis["acct-remote"].ListFilesCallCount;
        await mainVm.SyncNowAsync();
        Assert.True(factory.CreatedApis["acct-local"].ListFilesCallCount > beforeLocal);
        Assert.True(factory.CreatedApis["acct-remote"].ListFilesCallCount > beforeRemote);

        // Toggle Pause All pauses both enabled accounts
        await mainVm.TogglePauseResumeAsync();
        Assert.True(mainVm.IsPaused);
        Assert.All(mainVm.Accounts, a => Assert.True(a.IsPaused));

        // Add & remove account
        await mainVm.AddAccountAsync();
        Assert.Equal(3, mainVm.Accounts.Count);
        await mainVm.ConfirmRemoveSelectedAccountAsync();
        Assert.Equal(2, mainVm.Accounts.Count);
    }
}
