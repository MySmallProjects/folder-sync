using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Client.Sync.Coordinator;
using FolderSyncEr.Client.Sync.Database;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FolderSyncEr.Client.App.ViewModels;

public enum TrayIconState
{
    Disconnected,
    Active,
    Synced
}

public partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly ISecretStore _secretStore;
    private readonly IAccountApiFactory _accountApiFactory;
    private readonly ClientSettingsManager _settingsManager;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly BackoffRetryPolicy _fallbackBackoffPolicy = new();
    private readonly string? _baseLogsDirectory;
    private readonly bool _isLegacySingleAccountMode;
    private bool _isInitializing;
    private Timer? _statusTickerTimer;
    private bool _isReconnecting;
    private bool _isDisposed;

    public ObservableCollection<AccountViewModel> Accounts { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedAccount))]
    [NotifyPropertyChangedFor(nameof(Connection))]
    [NotifyPropertyChangedFor(nameof(Login))]
    [NotifyPropertyChangedFor(nameof(Folder))]
    [NotifyPropertyChangedFor(nameof(Coordinator))]
    [NotifyPropertyChangedFor(nameof(BackoffPolicy))]
    [NotifyPropertyChangedFor(nameof(IsReadyForSync))]
    [NotifyPropertyChangedFor(nameof(ConnectionStatusBrush))]
    [NotifyPropertyChangedFor(nameof(ConnectionStatusToolTip))]
    [NotifyPropertyChangedFor(nameof(CurrentTrayIconState))]
    private AccountViewModel? _selectedAccount;

    public bool HasSelectedAccount => SelectedAccount != null;

    // Convenience accessors forwarding to the currently selected account
    public ConnectionCheckViewModel Connection => SelectedAccount?.Connection!;
    public LoginViewModel Login => SelectedAccount?.Login!;
    public FolderSelectionViewModel Folder => SelectedAccount?.Folder!;
    public SyncCoordinator? Coordinator => SelectedAccount?.Coordinator;
    public BackoffRetryPolicy BackoffPolicy => SelectedAccount?.BackoffPolicy ?? _fallbackBackoffPolicy;

    public ExplorerViewModel Explorer { get; }
    public SnapshotsViewModel Snapshots { get; }
    public ActivitiesViewModel Activities { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }
    public NotesViewModel Notes { get; }
    public ConflictPromptViewModel ConflictPrompt { get; }
    public INetworkConnectivityService NetworkConnectivity { get; }
    public IClientActivityService ActivityService { get; }

    [ObservableProperty]
    private int _selectedTabIndex;

    // Tab order in MainWindow.axaml: Activities | Explorer | Server Logs | Settings | Accounts | Notes | Snapshots
    public const int ActivitiesTabIndex = 0;
    public const int ExplorerTabIndex = 1;
    public const int LogsTabIndex = 2;
    public const int SettingsTabIndex = 3;
    public const int AccountTabIndex = 4;
    public const int NotesTabIndex = 5;
    public const int SnapshotsTabIndex = 6;

    partial void OnSelectedAccountChanged(AccountViewModel? value)
    {
        if (Settings != null)
        {
            Settings.CurrentSyncFolder = value?.Folder.SelectedFolderPath ?? string.Empty;
            Settings.ServerUrl = value?.Connection.ServerUrl ?? string.Empty;
        }

        if (!_isInitializing)
        {
            Explorer.ResetForAccountSwitch();
            Snapshots.ResetForAccountSwitch();
            _ = PersistAccountsToSettingsAsync();
            _ = RefreshSelectedAccountViewsAsync();
            if (value?.Login.IsLoggedIn == true && value.Connection.IsConnected)
            {
                _ = value.RefreshStorageQuotaAsync();
            }
            if (SelectedTabIndex == SnapshotsTabIndex)
            {
                _ = Snapshots.RefreshAsync();
            }
        }

        RefreshAggregateStatus();
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == ExplorerTabIndex)
        {
            _ = Explorer.RefreshIfDirtyAsync();
        }
        else if (value == ActivitiesTabIndex)
        {
            Activities.UpdateWhenTimes();
        }
        else if (value == LogsTabIndex && Accounts.Any(a => a.Login.IsLoggedIn && a.Connection.IsConnected))
        {
            _ = Logs.RefreshAsync();
        }
        else if (value == AccountTabIndex && SelectedAccount?.Login.IsLoggedIn == true)
        {
            _ = SelectedAccount.Login.RefreshDevicesAsync();
            _ = SelectedAccount.RefreshStorageQuotaAsync();
        }
        else if (value == NotesTabIndex)
        {
            _ = Notes.RefreshFromDiskAsync();
        }
        else if (value == SnapshotsTabIndex)
        {
            _ = Snapshots.RefreshAsync();
        }
    }

    [ObservableProperty]
    private bool _isServerUnreachable;

    public event EventHandler<bool>? ServerReachabilityChanged;

    [ObservableProperty]
    private string _secretStoreDescription;

    [ObservableProperty]
    private bool _isSecretStoreInsecure;

    [ObservableProperty]
    private string _syncStatusSummary = "Ready";

    public IBrush ConnectionStatusBrush
    {
        get
        {
            var enabled = Accounts.Where(a => a.IsEnabled).ToList();
            if (enabled.Count == 0)
            {
                return ServerNotFoundBrush;
            }

            if (enabled.All(a => a.Connection.IsConnected && a.Login.IsLoggedIn))
            {
                return SignedInBrush;
            }

            if (enabled.Any(a => a.Connection.IsConnected))
            {
                return ServerFoundNotLoggedInBrush;
            }

            return ServerNotFoundBrush;
        }
    }

    public string ConnectionStatusToolTip
    {
        get
        {
            var enabled = Accounts.Where(a => a.IsEnabled).ToList();
            if (enabled.Count == 0)
            {
                return "No enabled accounts";
            }

            if (enabled.Count == 1)
            {
                var acct = enabled[0];
                if (!acct.Connection.IsConnected)
                {
                    if (!NetworkConnectivity.IsNetworkAvailable)
                        return "Server not found (Network offline)";
                    if (acct.IsServerUnreachable || IsServerUnreachable)
                        return "Server not found (Server unreachable)";
                    return "Server not found";
                }
                if (!acct.Login.IsLoggedIn)
                    return "Server online — Not signed in";
                if (!string.IsNullOrWhiteSpace(acct.Login.LoggedInUserText))
                    return $"Connected and signed in as {acct.Login.LoggedInUserText}";
                return "Connected and signed in";
            }

            var connectedAndSignedIn = enabled.Count(a => a.Connection.IsConnected && a.Login.IsLoggedIn);
            return $"{connectedAndSignedIn}/{enabled.Count} enabled accounts connected and signed in";
        }
    }

    private static readonly IBrush ServerNotFoundBrush = Brush.Parse("#EF4444"); // Red: server not found
    private static readonly IBrush ServerFoundNotLoggedInBrush = Brush.Parse("#F59E0B"); // Amber: partial / not signed in
    private static readonly IBrush SignedInBrush = Brush.Parse("#10B981"); // Green: all signed in

    [ObservableProperty]
    private bool _showElevationWarning;

    [ObservableProperty]
    private string _elevationWarningText = string.Empty;

    [RelayCommand]
    private void DismissElevationWarning()
    {
        ShowElevationWarning = false;
    }

    [ObservableProperty]
    private bool _isSynchronizing;

    partial void OnIsSynchronizingChanged(bool value) => OnPropertyChanged(nameof(CurrentTrayIconState));

    [ObservableProperty]
    private bool _isPaused;

    public string PauseResumeButtonText => IsPaused ? "▶ Resume All" : "⏸ Pause All";

    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseResumeButtonText));

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    private string _progressItem = string.Empty;

    [ObservableProperty]
    private DateTime? _lastSuccessfulSyncUtc;

    partial void OnLastSuccessfulSyncUtcChanged(DateTime? value) => UpdateLastSyncDisplay();

    [ObservableProperty]
    private string _lastSyncText = "Never";

    [ObservableProperty]
    private string _lastSyncToolTip = "No successful sync yet";

    [ObservableProperty]
    private bool _showRetryIndicator;

    [ObservableProperty]
    private string _retryStatusText = string.Empty;

    [ObservableProperty]
    private string _retryToolTip = string.Empty;

    [ObservableProperty]
    private IBrush _retryStatusBrush = RetryAmberBrush;

    [ObservableProperty]
    private bool _showRemoveAccountConfirmation;

    public string RemoveAccountConfirmationText => SelectedAccount != null
        ? $"Remove account '{SelectedAccount.DisplayName}'? Syncing will stop and its saved login token will be cleared. Local files on disk will not be deleted."
        : string.Empty;

    private static readonly IBrush RetryAmberBrush = Brush.Parse("#F59E0B"); // Amber
    private static readonly IBrush RetryRedBrush = Brush.Parse("#EF4444");   // Red

    public bool IsReadyForSync => Accounts.Any(a => a.IsReadyForSync);

    public TrayIconState CurrentTrayIconState
    {
        get
        {
            var enabled = Accounts.Where(a => a.IsEnabled).ToList();
            if (enabled.Count == 0 || enabled.All(a => !a.Connection.IsConnected))
            {
                return TrayIconState.Disconnected;
            }

            if (enabled.Any(a => !a.Connection.IsConnected))
            {
                return TrayIconState.Disconnected;
            }

            if (IsSynchronizing || enabled.Any(a => a.IsSynchronizing))
            {
                return TrayIconState.Active;
            }

            if (enabled.Count == 1 && SelectedAccount == enabled[0])
            {
                if (enabled[0].Login.IsLoggedIn && enabled[0].Folder.IsFolderSelected && Explorer.AreAllFilesInSync)
                {
                    return TrayIconState.Synced;
                }
                return TrayIconState.Active;
            }

            if (enabled.All(a => a.Login.IsLoggedIn && a.Folder.IsFolderSelected && a.LastSuccessfulSyncUtc != null && !a.IsServerUnreachable))
            {
                return TrayIconState.Synced;
            }

            return TrayIconState.Active;
        }
    }

    /// <summary>
    /// Primary multi-account constructor used by DI in Program.cs.
    /// </summary>
    public MainWindowViewModel(
        ISecretStore secretStore,
        IAccountApiFactory accountApiFactory,
        ClientSettingsManager? settingsManager = null,
        ILoggerFactory? loggerFactory = null,
        INetworkConnectivityService? networkConnectivity = null,
        IClientActivityService? activityService = null,
        string? baseLogsDirectory = null,
        IAutoStartService? autoStartService = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _accountApiFactory = accountApiFactory ?? throw new ArgumentNullException(nameof(accountApiFactory));
        _settingsManager = settingsManager ?? new ClientSettingsManager();
        _loggerFactory = loggerFactory;
        _baseLogsDirectory = baseLogsDirectory;
        _isLegacySingleAccountMode = false;

        NetworkConnectivity = networkConnectivity ?? new NetworkConnectivityService();
        ActivityService = activityService ?? new ClientActivityService();
        Activities = new ActivitiesViewModel(ActivityService);
        ConflictPrompt = new ConflictPromptViewModel();

        Explorer = new ExplorerViewModel(() =>
        {
            var acct = SelectedAccount;
            if (acct == null) return null;
            return new ExplorerAccountContext(
                Api: acct.Api,
                SyncFolderPath: acct.Folder.SelectedFolderPath,
                IsEnabled: acct.IsEnabled,
                IsPaused: acct.IsPaused,
                IsConnected: acct.Connection.IsConnected && !acct.IsServerUnreachable,
                IsLoggedIn: acct.Login.IsLoggedIn,
                LastSuccessfulSyncUtc: acct.LastSuccessfulSyncUtc,
                ReadLastKnownStatesAsync: ct => acct.Coordinator != null
                    ? acct.Coordinator.GetLastKnownSyncStatesAsync(ct)
                    : SyncStateSnapshotReader.ReadFromFolderAsync(acct.Folder.SelectedFolderPath, ct),
                RequestSyncAsync: () => acct.SyncNowAsync(),
                ActivityService: ActivityService,
                AccountId: acct.Id,
                AccountLabel: acct.DisplayName);
        });

        Snapshots = new SnapshotsViewModel(() =>
        {
            var acct = SelectedAccount;
            if (acct == null) return null;
            var isConnected = acct.Connection.IsConnected && !acct.IsServerUnreachable;
            var isSynced = acct.AreAllFilesInSync || (Explorer.AreAllFilesInSync && acct.LastSuccessfulSyncUtc != null);
            return new SnapshotAccountContext(
                Api: acct.Api,
                IsEnabled: acct.IsEnabled,
                IsConnected: isConnected,
                IsLoggedIn: acct.Login.IsLoggedIn,
                IsSyncedWithServer: isSynced,
                IsSynchronizing: acct.IsSynchronizing,
                RequestSyncAsync: async () =>
                {
                    await acct.SyncNowAsync();
                    await Explorer.RefreshAsync();
                },
                RefreshStorageQuotaAsync: () => acct.RefreshStorageQuotaAsync(),
                ActivityService: ActivityService,
                AccountId: acct.Id,
                AccountLabel: acct.DisplayName);
        });

        Logs = new LogsViewModel(
            () => Accounts.Select(a => new ServerLogSource(
                a.Id,
                a.DisplayName,
                a.Api,
                a.Connection.IsConnected,
                a.Login.IsLoggedIn)).ToList(),
            () => SelectedTabIndex == LogsTabIndex && Accounts.Any(a => a.Connection.IsConnected && a.Login.IsLoggedIn));

        Settings = new SettingsViewModel(
            () => SelectedAccount?.Api,
            _secretStore,
            _settingsManager,
            () => SelectedAccount?.Folder.SelectedFolderPath,
            async newFolder =>
            {
                if (SelectedAccount != null)
                {
                    await SelectedAccount.Folder.SaveAndSetFolderPathAsync(newFolder);
                }
            },
            newPolicy => ApplyGlobalSyncSettingsToAllAccounts(),
            autoStartService);

        Notes = new NotesViewModel(
            () => SelectedAccount?.Folder.SelectedFolderPath,
            ActivityService,
            () => SelectedAccount != null ? (SelectedAccount.Id, SelectedAccount.DisplayName) : (null, null));

        _secretStoreDescription = secretStore.Description;
        _isSecretStoreInsecure = secretStore.IsInsecureFallback;

        InitializeSharedWiring();
    }

    /// <summary>
    /// Backward-compatible single-account constructor retained for existing unit tests.
    /// </summary>
    public MainWindowViewModel(
        ISecretStore secretStore,
        IFileSyncApi api,
        ConnectionCheckViewModel connection,
        LoginViewModel login,
        FolderSelectionViewModel folder,
        ClientSettingsManager? settingsManager = null,
        ILoggerFactory? loggerFactory = null,
        INetworkConnectivityService? networkConnectivity = null,
        BackoffRetryPolicy? backoffPolicy = null,
        IClientActivityService? activityService = null)
        : this(
            secretStore,
            new AccountApiFactory(secretStore, loggerFactory),
            settingsManager,
            loggerFactory,
            networkConnectivity,
            activityService)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(folder);

        _isLegacySingleAccountMode = true;
        var tokenManager = new AuthTokenManager(secretStore, (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<AuthTokenManager>(), AccountConfig.DefaultLegacyAccountId);
        var bundle = new AccountApiBundle(tokenManager, api, ownedHttpClient: null);
        var config = new AccountConfig
        {
            Id = AccountConfig.DefaultLegacyAccountId,
            ServerUrl = api.ServerUrl,
            SyncFolderPath = folder.SelectedFolderPath
        };

        var account = new AccountViewModel(
            config: config,
            secretStore: secretStore,
            apiFactory: _accountApiFactory,
            sharedActivityService: ActivityService,
            sharedConflictPrompt: ConflictPrompt,
            networkConnectivity: NetworkConnectivity,
            getGlobalSyncSettings: GetGlobalSyncSettingsSnapshot,
            validateFolderOverlap: ValidateFolderOverlap,
            onConfigChanged: PersistAccountsToSettingsAsync,
            onStateChanged: OnAccountStateChanged,
            onSyncCompleted: OnAccountSyncCompleted,
            baseLogsDirectory: _baseLogsDirectory,
            prebuiltApiBundle: bundle,
            backoffPolicy: backoffPolicy,
            loggerFactoryOverride: loggerFactory ?? NullLoggerFactory.Instance,
            prebuiltConnection: connection,
            prebuiltLogin: login,
            prebuiltFolder: folder);

        Accounts.Add(account);
        SelectedAccount = account;
        SyncAccountFilterDropdowns();
    }

    private void InitializeSharedWiring()
    {
        // Check for elevated / sudo privileges
        if (PrivilegeDetector.IsRunningAsRoot() || PrivilegeDetector.IsInvokedViaSudo())
        {
            ShowElevationWarning = true;
            ElevationWarningText = PrivilegeDetector.IsInvokedViaSudo()
                ? $"⚠️ Running via sudo (invoked by '{PrivilegeDetector.GetInvokingUsername()}'). Regular user mode is recommended so synced files maintain standard user permissions."
                : "⚠️ Running as root. Regular user mode is recommended so synced files maintain standard user permissions.";
        }

        Explorer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Explorer.AreAllFilesInSync))
            {
                if (SelectedAccount != null)
                {
                    SelectedAccount.AreAllFilesInSync = Explorer.AreAllFilesInSync;
                }
                Snapshots.UpdateAvailabilityFromContext();
                OnPropertyChanged(nameof(CurrentTrayIconState));
            }
        };

        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Settings.ServerUrl) && SelectedAccount != null && _isLegacySingleAccountMode)
            {
                if (!string.IsNullOrWhiteSpace(Settings.ServerUrl))
                {
                    SelectedAccount.Api.ServerUrl = Settings.ServerUrl;
                }
                if (SelectedAccount.Connection.ServerUrl != Settings.ServerUrl)
                {
                    SelectedAccount.Connection.ServerUrl = Settings.ServerUrl;
                }
            }
            if (e.PropertyName is nameof(Settings.UpdateCooldownSeconds) or nameof(Settings.MaxWaitSeconds) or nameof(Settings.SelectedConflictPolicy))
            {
                ApplyGlobalSyncSettingsToAllAccounts();
            }
            if (e.PropertyName == nameof(Settings.ShowExplorerTab) && SelectedTabIndex == ExplorerTabIndex && !Settings.ShowExplorerTab)
            {
                SelectedTabIndex = ActivitiesTabIndex;
            }
            else if (e.PropertyName == nameof(Settings.ShowServerLogsTab) && SelectedTabIndex == LogsTabIndex && !Settings.ShowServerLogsTab)
            {
                SelectedTabIndex = SettingsTabIndex;
            }
            else if (e.PropertyName == nameof(Settings.ShowNotesTab) && SelectedTabIndex == NotesTabIndex && !Settings.ShowNotesTab)
            {
                SelectedTabIndex = ActivitiesTabIndex;
            }
        };

        NetworkConnectivity.ConnectivityChanged += (_, isAvailable) =>
        {
            if (isAvailable)
            {
                ActivityService.LogActivity("Network restored", "Network");
                foreach (var acct in Accounts)
                {
                    acct.BackoffPolicy.Reset();
                }
                _ = TriggerReconnectAsync();
            }
            else
            {
                ActivityService.LogActivity("Network offline", "Network");
                IsServerUnreachable = false;
            }
            UpdateStatusAndCountdownDisplay();
        };

        NetworkConnectivity.AddressOrRouteChanged += (_, _) =>
        {
            if (NetworkConnectivity.IsNetworkAvailable)
            {
                _ = TriggerReconnectAsync();
            }
            UpdateStatusAndCountdownDisplay();
        };

        UpdateStatusAndCountdownDisplay();
        _statusTickerTimer = new Timer(_ => UpdateStatusAndCountdownDisplay(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private GlobalSyncSettingsSnapshot GetGlobalSyncSettingsSnapshot() => new(
        Settings.SelectedConflictPolicy,
        Settings.SyncIntervalSeconds,
        Settings.UpdateCooldownSeconds,
        Settings.MaxWaitSeconds);

    private void ApplyGlobalSyncSettingsToAllAccounts()
    {
        var snapshot = GetGlobalSyncSettingsSnapshot();
        foreach (var account in Accounts)
        {
            account.ApplyGlobalSyncSettings(snapshot);
        }
    }

    private string? ValidateFolderOverlap(AccountViewModel targetAccount, string candidatePath)
    {
        foreach (var other in Accounts)
        {
            if (ReferenceEquals(other, targetAccount)) continue;
            var otherPath = other.Folder.SelectedFolderPath;
            if (AccountPathValidator.HasOverlap(candidatePath, otherPath))
            {
                return $"This folder overlaps with account '{other.DisplayName}' ({otherPath}). Choose a separate directory.";
            }
        }
        return null;
    }

    private AccountViewModel CreateAccountViewModel(AccountConfig config)
    {
        return new AccountViewModel(
            config: config,
            secretStore: _secretStore,
            apiFactory: _accountApiFactory,
            sharedActivityService: ActivityService,
            sharedConflictPrompt: ConflictPrompt,
            networkConnectivity: NetworkConnectivity,
            getGlobalSyncSettings: GetGlobalSyncSettingsSnapshot,
            validateFolderOverlap: ValidateFolderOverlap,
            onConfigChanged: PersistAccountsToSettingsAsync,
            onStateChanged: OnAccountStateChanged,
            onSyncCompleted: OnAccountSyncCompleted,
            baseLogsDirectory: _baseLogsDirectory);
    }

    private void OnAccountStateChanged(AccountViewModel account)
    {
        RunOnUi(() =>
        {
            if (_isDisposed) return;

            SyncAccountFilterDropdowns();
            RefreshAggregateStatus();

            if (ReferenceEquals(account, SelectedAccount))
            {
                if (SelectedTabIndex == ExplorerTabIndex)
                {
                    _ = Explorer.RefreshAsync();
                }
                else
                {
                    Explorer.MarkDirty();
                }

                if (!account.Login.IsLoggedIn)
                {
                    if (!Accounts.Any(a => a.Login.IsLoggedIn) ||
                        string.Equals(Logs.SelectedAccountFilter?.AccountId, account.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        Logs.ClearDisplay();
                    }
                    if (!_isInitializing && Accounts.Count == 1)
                    {
                        SelectedTabIndex = AccountTabIndex;
                    }
                }
                else
                {
                    if (Settings != null)
                    {
                        Settings.CurrentSyncFolder = account.Folder.SelectedFolderPath ?? string.Empty;
                        Settings.ServerUrl = account.Connection.ServerUrl;
                    }
                }
            }
        });
    }

    private void OnAccountSyncCompleted(AccountViewModel account)
    {
        RunOnUi(() =>
        {
            if (_isDisposed) return;

            if (account.LastSuccessfulSyncUtc.HasValue &&
                (!LastSuccessfulSyncUtc.HasValue || account.LastSuccessfulSyncUtc > LastSuccessfulSyncUtc))
            {
                LastSuccessfulSyncUtc = account.LastSuccessfulSyncUtc;
            }

            if (ReferenceEquals(account, SelectedAccount))
            {
                if (SelectedTabIndex == ExplorerTabIndex)
                {
                    _ = Explorer.RefreshAsync();
                }
                else
                {
                    Explorer.MarkDirty();
                }
            }

            if (ReferenceEquals(account, SelectedAccount) && account.Login.IsLoggedIn)
            {
                _ = Notes.RefreshFromDiskAsync();
            }

            RefreshAggregateStatus();
        });
    }

    private void RefreshAggregateStatus()
    {
        Snapshots?.UpdateAvailabilityFromContext();
        var enabled = Accounts.Where(a => a.IsEnabled).ToList();
        var anySyncing = enabled.Any(a => a.IsSynchronizing);
        IsSynchronizing = anySyncing;
        IsPaused = enabled.Count > 0 && enabled.All(a => a.IsPaused);

        var anyUnreachable = enabled.Any(a => a.IsServerUnreachable);
        if (IsServerUnreachable != anyUnreachable)
        {
            IsServerUnreachable = anyUnreachable;
            ServerReachabilityChanged?.Invoke(this, !anyUnreachable);
        }

        if (anySyncing)
        {
            var active = enabled.First(a => a.IsSynchronizing);
            ProgressPercentage = active.ProgressPercentage;
            ProgressItem = enabled.Count > 1
                ? $"[{active.DisplayName}] {active.ProgressItem}"
                : active.ProgressItem;
            SyncStatusSummary = enabled.Count > 1
                ? $"Syncing {enabled.Count(a => a.IsSynchronizing)}/{enabled.Count} accounts..."
                : active.SyncStatusSummary;
        }
        else if (enabled.Count == 0)
        {
            SyncStatusSummary = "No active accounts";
        }
        else if (enabled.Count == 1)
        {
            SyncStatusSummary = enabled[0].SyncStatusSummary;
        }
        else
        {
            var ready = enabled.Count(a => a.IsReadyForSync && !a.IsPaused);
            var paused = enabled.Count(a => a.IsPaused);
            SyncStatusSummary = paused == enabled.Count
                ? $"All {enabled.Count} accounts paused"
                : $"{ready}/{enabled.Count} accounts active";
        }

        var latestSync = Accounts
            .Where(a => a.LastSuccessfulSyncUtc.HasValue)
            .Select(a => a.LastSuccessfulSyncUtc!.Value)
            .OrderByDescending(d => d)
            .FirstOrDefault();
        if (latestSync != default)
        {
            LastSuccessfulSyncUtc = latestSync;
        }

        OnPropertyChanged(nameof(ConnectionStatusBrush));
        OnPropertyChanged(nameof(ConnectionStatusToolTip));
        OnPropertyChanged(nameof(IsReadyForSync));
        OnPropertyChanged(nameof(CurrentTrayIconState));
        UpdateStatusAndCountdownDisplay();
    }

    private void SyncAccountFilterDropdowns()
    {
        var items = Accounts.Select(a => (a.Id, a.DisplayName)).ToList();
        Activities.SyncAccountFilters(items);
        Logs.SyncAccountFilters(items);
    }

    private async Task RefreshSelectedAccountViewsAsync()
    {
        var acct = SelectedAccount;
        if (acct == null)
        {
            Explorer.Clear();
            await Notes.LoadAsync();
            return;
        }

        if (SelectedTabIndex == ExplorerTabIndex)
        {
            await Explorer.RefreshAsync();
        }
        else
        {
            Explorer.MarkDirty();
        }

        if (SelectedTabIndex == AccountTabIndex && acct.Login.IsLoggedIn)
        {
            await acct.Login.RefreshDevicesAsync();
        }

        await Notes.LoadAsync();
    }

    public bool IsStartupInitialized { get; private set; }

    public async Task InitializeAsync()
    {
        IsStartupInitialized = true;
        _isInitializing = true;
        Settings.IsInitialized = false;

        try
        {
            var appSettings = await _settingsManager.LoadSettingsAsync();
            if (appSettings != null)
            {
                Settings.SyncIntervalSeconds = appSettings.SyncIntervalSeconds;
                Settings.UpdateCooldownSeconds = appSettings.UpdateCooldownSeconds;
                Settings.MaxWaitSeconds = appSettings.MaxWaitSeconds;
                Settings.CloseToTray = appSettings.CloseToTray;
                Settings.StartMinimized = appSettings.StartMinimized;
                Settings.SyncAutoStartState(appSettings.StartOnSystemStartup);
                Settings.AllowUntrustedCertificates = appSettings.AllowUntrustedCertificates;
                Settings.ShowExplorerTab = appSettings.ShowExplorerTab;
                Settings.ShowServerLogsTab = appSettings.ShowServerLogsTab;
                Settings.ShowNotesTab = appSettings.ShowNotesTab;
                if (Enum.TryParse<ConflictPolicy>(appSettings.ConflictPolicy, out var pol))
                {
                    Settings.SelectedConflictPolicy = pol;
                }

                if (_isLegacySingleAccountMode && SelectedAccount != null)
                {
                    if (!string.IsNullOrWhiteSpace(appSettings.ServerUrl))
                    {
                        SelectedAccount.Api.ServerUrl = appSettings.ServerUrl;
                        SelectedAccount.Connection.ServerUrl = appSettings.ServerUrl;
                        Settings.ServerUrl = appSettings.ServerUrl;
                    }
                    await SelectedAccount.Connection.InitializeAsync();
                    await SelectedAccount.Connection.CheckConnectionAsync();
                    await SelectedAccount.Login.InitializeSessionAsync(fetchDevicesFromServer: SelectedAccount.Connection.IsConnected);
                    await SelectedAccount.Folder.InitializeFolderAsync();
                    if (string.IsNullOrWhiteSpace(SelectedAccount.Folder.SelectedFolderPath) &&
                        !string.IsNullOrWhiteSpace(appSettings.SyncFolderPath))
                    {
                        await SelectedAccount.Folder.SaveAndSetFolderPathAsync(appSettings.SyncFolderPath);
                    }
                }
                else
                {
                    appSettings.EnsureAccountsMigrated();

                    // Dispose any previously loaded accounts
                    foreach (var existing in Accounts)
                    {
                        existing.Dispose();
                    }
                    Accounts.Clear();

                    foreach (var cfg in appSettings.Accounts)
                    {
                        var acctVm = CreateAccountViewModel(cfg);
                        Accounts.Add(acctVm);
                    }

                    SelectedAccount = Accounts.FirstOrDefault(a =>
                        string.Equals(a.Id, appSettings.SelectedAccountId, StringComparison.OrdinalIgnoreCase))
                        ?? Accounts.FirstOrDefault();

                    SyncAccountFilterDropdowns();

                    // Initialize all accounts concurrently
                    await Task.WhenAll(Accounts.Select(a => a.InitializeAsync()));
                }
            }

            await Notes.LoadAsync();
            Settings.CurrentSyncFolder = SelectedAccount?.Folder.SelectedFolderPath ?? string.Empty;
            Settings.ServerUrl = SelectedAccount?.Connection.ServerUrl ?? string.Empty;
            Settings.IsInitialized = true;
        }
        finally
        {
            _isInitializing = false;
        }

        if (_isLegacySingleAccountMode && SelectedAccount != null &&
            SelectedAccount.Login.IsLoggedIn && SelectedAccount.Folder.IsFolderSelected)
        {
            SelectedAccount.RebuildCoordinator();
        }

        RefreshAggregateStatus();

        if (SelectedAccount != null && SelectedAccount.Login.IsLoggedIn && SelectedAccount.Folder.IsFolderSelected)
        {
            await Explorer.RefreshAsync();
            SelectedTabIndex = ActivitiesTabIndex;
        }
        else if (Accounts.Any(a => a.Login.IsLoggedIn && a.Folder.IsFolderSelected))
        {
            SelectedAccount = Accounts.First(a => a.Login.IsLoggedIn && a.Folder.IsFolderSelected);
            await Explorer.RefreshAsync();
            SelectedTabIndex = ActivitiesTabIndex;
        }
        else
        {
            SelectedTabIndex = AccountTabIndex;
        }
    }

    public async Task PersistAccountsToSettingsAsync()
    {
        if (_isInitializing || _isLegacySingleAccountMode)
        {
            return;
        }

        try
        {
            var settings = await _settingsManager.LoadSettingsAsync();
            settings.Accounts = Accounts.Select(a => a.ToConfig()).ToList();
            settings.SelectedAccountId = SelectedAccount?.Id;
            if (SelectedAccount != null)
            {
                settings.ServerUrl = SelectedAccount.Connection.ServerUrl;
                settings.SyncFolderPath = SelectedAccount.Folder.SelectedFolderPath;
                settings.AllowUntrustedCertificates = SelectedAccount.AllowUntrustedCertificates;
            }
            await _settingsManager.SaveSettingsAsync(settings);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ACCOUNTS PERSIST ERROR] {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task AddAccountAsync()
    {
        var newConfig = new AccountConfig
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = $"Account {Accounts.Count + 1}",
            ServerUrl = "http://localhost:5000",
            AllowUntrustedCertificates = false,
            SyncFolderPath = null,
            IsEnabled = true,
            IsPaused = false
        };

        var vm = CreateAccountViewModel(newConfig);
        Accounts.Add(vm);
        SelectedAccount = vm;
        ShowRemoveAccountConfirmation = false;
        SyncAccountFilterDropdowns();
        await PersistAccountsToSettingsAsync();
        RefreshAggregateStatus();
        SelectedTabIndex = AccountTabIndex;
    }

    [RelayCommand]
    public void RequestRemoveSelectedAccount()
    {
        if (SelectedAccount == null) return;
        OnPropertyChanged(nameof(RemoveAccountConfirmationText));
        ShowRemoveAccountConfirmation = true;
    }

    [RelayCommand]
    public void CancelRemoveAccount()
    {
        ShowRemoveAccountConfirmation = false;
    }

    [RelayCommand]
    public async Task ConfirmRemoveSelectedAccountAsync()
    {
        ShowRemoveAccountConfirmation = false;
        var target = SelectedAccount;
        if (target == null) return;

        var label = target.DisplayName;
        var id = target.Id;

        try
        {
            await target.TokenManager.ClearSessionAsync();
        }
        catch { }

        target.Dispose();
        Accounts.Remove(target);
        SelectedAccount = Accounts.FirstOrDefault();

        ActivityService.LogActivity($"Removed account {label}", "Auth", accountId: id, accountLabel: label);
        SyncAccountFilterDropdowns();
        await PersistAccountsToSettingsAsync();
        RefreshAggregateStatus();
        await RefreshSelectedAccountViewsAsync();
    }

    public void RebuildCoordinator()
    {
        SelectedAccount?.RebuildCoordinator();
    }

    [RelayCommand]
    public async Task SyncNowAsync()
    {
        var activeAccounts = Accounts
            .Where(a => a.IsEnabled && !a.IsPaused)
            .ToList();

        if (activeAccounts.Count == 0)
        {
            SyncStatusSummary = "No active accounts to sync.";
            return;
        }

        IsSynchronizing = true;
        SyncStatusSummary = activeAccounts.Count == 1
            ? "Starting sync run..."
            : $"Syncing {activeAccounts.Count} active accounts...";
        ProgressPercentage = 0;
        ProgressItem = string.Empty;

        try
        {
            await Task.WhenAll(activeAccounts.Select(a => a.SyncNowAsync()));
        }
        finally
        {
            IsSynchronizing = false;
            RefreshAggregateStatus();
            if (SelectedAccount != null && SelectedTabIndex == ExplorerTabIndex)
            {
                await Explorer.RefreshAsync();
            }
        }
    }

    [RelayCommand]
    public async Task TogglePauseResumeAsync()
    {
        var enabled = Accounts.Where(a => a.IsEnabled).ToList();
        if (enabled.Count == 0) return;

        var targetPaused = !IsPaused;
        await Task.WhenAll(enabled.Select(a => a.SetPausedAsync(targetPaused)));
        RefreshAggregateStatus();
    }

    public void UpdateLastSyncDisplay() => UpdateStatusAndCountdownDisplay();

    public void UpdateStatusAndCountdownDisplay()
    {
        if (_isDisposed) return;

        void DoUpdate()
        {
            if (_isDisposed) return;

            if (LastSuccessfulSyncUtc == null)
            {
                LastSyncText = "Never";
                LastSyncToolTip = "No successful sync yet";
            }
            else
            {
                var dt = LastSuccessfulSyncUtc.Value;
                var fullDateTimeStr = dt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

                if (Accounts.Any(a => a.IsEnabled && a.Connection.IsConnected))
                {
                    LastSyncText = dt.ToString("HH:mm:ss 'UTC'");
                    LastSyncToolTip = $"Last successful sync: {fullDateTimeStr}";
                }
                else
                {
                    var timeAgo = FormatTimeAgo(DateTime.UtcNow - dt);
                    LastSyncText = timeAgo;
                    LastSyncToolTip = $"Last successful sync: {fullDateTimeStr} ({timeAgo})";
                }
            }

            var isNetworkAvailable = NetworkConnectivity.IsNetworkAvailable;
            if (!isNetworkAvailable)
            {
                ShowRetryIndicator = true;
                RetryStatusText = "Network Offline";
                RetryToolTip = "No active network adapters detected (Retries paused until network reconnects)";
                RetryStatusBrush = RetryRedBrush;
                return;
            }

            var disconnected = Accounts.Where(a => a.IsEnabled && !a.Connection.IsConnected).ToList();
            if (disconnected.Count > 0)
            {
                ShowRetryIndicator = true;
                var nextAccount = disconnected
                    .OrderBy(a => a.BackoffPolicy.GetRemainingTime() ?? TimeSpan.Zero)
                    .First();
                var remaining = nextAccount.BackoffPolicy.GetRemainingTime();
                if (remaining != null && remaining.Value > TimeSpan.Zero)
                {
                    var prefix = disconnected.Count > 1 ? $"{disconnected.Count} offline • " : string.Empty;
                    RetryStatusText = $"{prefix}Next retry in {BackoffRetryPolicy.FormatCountdown(remaining.Value)}";
                    var approx = BackoffRetryPolicy.FormatInterval(nextAccount.BackoffPolicy.CurrentDelay);
                    RetryToolTip = $"Attempt #{nextAccount.BackoffPolicy.ConsecutiveFailures} ({nextAccount.DisplayName}) • Backoff interval: ~{approx}";
                    RetryStatusBrush = RetryAmberBrush;
                }
                else
                {
                    if (!_isReconnecting)
                    {
                        _ = TriggerReconnectAsync();
                    }
                    RetryStatusText = "Connecting...";
                    RetryToolTip = "Attempting to reconnect to server...";
                    RetryStatusBrush = RetryAmberBrush;
                }
            }
            else
            {
                ShowRetryIndicator = false;
            }

            Activities.UpdateWhenTimes();
        }

        if (Avalonia.Application.Current == null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            DoUpdate();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(DoUpdate);
        }
    }

    private static void RunOnUi(Action action)
    {
        if (Avalonia.Application.Current == null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            action();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }

    public async Task TriggerReconnectAsync()
    {
        if (_isReconnecting || _isDisposed) return;
        _isReconnecting = true;
        try
        {
            if (!NetworkConnectivity.IsNetworkAvailable)
                return;

            var enabled = Accounts.Where(a => a.IsEnabled).ToList();
            await Task.WhenAll(enabled.Select(a => a.TriggerReconnectAsync()));
        }
        catch (Exception ex)
        {
            _loggerFactory?.CreateLogger<MainWindowViewModel>()?.LogWarning(ex, "Failed during reconnect attempt.");
        }
        finally
        {
            _isReconnecting = false;
            RefreshAggregateStatus();
        }
    }

    public static string FormatTimeAgo(TimeSpan diff)
    {
        if (diff < TimeSpan.Zero)
            diff = TimeSpan.Zero;

        if (diff.TotalMinutes < 1)
        {
            var sec = (int)diff.TotalSeconds;
            return sec <= 1 ? "1s ago" : $"{sec}s ago";
        }

        if (diff.TotalHours < 1)
        {
            var mins = (int)diff.TotalMinutes;
            return $"{mins}min ago";
        }

        if (diff.TotalDays >= 1)
        {
            var days = (int)diff.TotalDays;
            var remHours = diff.Hours;
            return remHours > 0 ? $"{days}d {remHours}hr ago" : $"{days}d ago";
        }

        var hours = (int)diff.TotalHours;
        var remainingMins = diff.Minutes;
        return remainingMins > 0 ? $"{hours}hr {remainingMins}min ago" : $"{hours}hr ago";
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try
        {
            _statusTickerTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _statusTickerTimer?.Dispose();
        }
        catch { }
        _statusTickerTimer = null;
        try { NetworkConnectivity.Dispose(); } catch { }
        foreach (var acct in Accounts)
        {
            try { acct.Dispose(); } catch { }
        }
        try { Logs.Dispose(); } catch { }
        try { ActivityService.Dispose(); } catch { }
    }
}
