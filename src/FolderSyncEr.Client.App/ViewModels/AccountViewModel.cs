using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Client.Sync.Coordinator;
using Microsoft.Extensions.Logging;

namespace FolderSyncEr.Client.App.ViewModels;

public sealed record GlobalSyncSettingsSnapshot(
    ConflictPolicy ConflictPolicy,
    int SyncIntervalSeconds,
    int UpdateCooldownSeconds,
    int MaxWaitSeconds);

public partial class AccountViewModel : ViewModelBase, IDisposable
{
    private readonly AccountApiBundle _apiBundle;
    private readonly IClientActivityService _scopedActivityService;
    private readonly IConflictPromptHandler _scopedConflictPrompt;
    private readonly INetworkConnectivityService _networkConnectivity;
    private readonly Func<GlobalSyncSettingsSnapshot> _getGlobalSyncSettings;
    private readonly Func<AccountViewModel, string, string?> _validateFolderOverlap;
    private readonly Func<Task> _onConfigChanged;
    private readonly Action<AccountViewModel> _onStateChanged;
    private readonly Action<AccountViewModel> _onSyncCompleted;
    private readonly ClientFileLoggerProvider? _accountFileLoggerProvider;
    private readonly ILoggerFactory? _accountLoggerFactory;
    private readonly bool _ownsLoggerFactory;

    private bool _isInitializing;
    private bool _isReconnecting;
    private bool _isDisposed;
    private bool? _lastReportedConnected;

    public string Id { get; }
    public IFileSyncApi Api => _apiBundle.Api;
    public AuthTokenManager TokenManager => _apiBundle.TokenManager;
    public ConnectionCheckViewModel Connection { get; }
    public LoginViewModel Login { get; }
    public FolderSelectionViewModel Folder { get; }
    public BackoffRetryPolicy BackoffPolicy { get; }
    public SyncCoordinator? Coordinator { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _name = string.Empty;

    partial void OnNameChanged(string value)
    {
        if (!_isInitializing)
        {
            _ = _onConfigChanged();
            _onStateChanged(this);
        }
    }

    [ObservableProperty]
    private bool _allowUntrustedCertificates;

    partial void OnAllowUntrustedCertificatesChanged(bool value)
    {
        if (!_isInitializing)
        {
            _ = _onConfigChanged();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBrush))]
    [NotifyPropertyChangedFor(nameof(StatusToolTip))]
    [NotifyPropertyChangedFor(nameof(EnableButtonText))]
    [NotifyPropertyChangedFor(nameof(IsReadyForSync))]
    private bool _isEnabled = true;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_isInitializing) return;

        if (!value)
        {
            Coordinator?.Dispose();
            Coordinator = null;
            IsSynchronizing = false;
            SyncStatusSummary = "Disabled";
            _scopedActivityService.LogActivity("Account disabled", "Sync");
        }
        else
        {
            SyncStatusSummary = "Enabled";
            _scopedActivityService.LogActivity("Account enabled", "Sync");
            if (Login.IsLoggedIn && Folder.IsFolderSelected)
            {
                RebuildCoordinator();
            }
        }

        _ = _onConfigChanged();
        _onStateChanged(this);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseResumeButtonText))]
    [NotifyPropertyChangedFor(nameof(StatusBrush))]
    [NotifyPropertyChangedFor(nameof(StatusToolTip))]
    private bool _isPaused;

    public string PauseResumeButtonText => IsPaused ? "▶ Resume" : "⏸ Pause";
    public string EnableButtonText => IsEnabled ? "Disable" : "Enable";

    [ObservableProperty]
    private string _newSyncFolderInput = string.Empty;

    [ObservableProperty]
    private bool _showFolderChangeConfirmation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderStatusMessage))]
    private string _folderStatusMessage = string.Empty;

    public bool HasFolderStatusMessage => !string.IsNullOrWhiteSpace(FolderStatusMessage);

    [ObservableProperty]
    private string _currentLogFilePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenLogStatus))]
    private string? _openLogStatus;

    public bool HasOpenLogStatus => !string.IsNullOrWhiteSpace(OpenLogStatus);

    [ObservableProperty]
    private bool _isSynchronizing;

    // Storage & Quota Breakdown (shown in Accounts tab between Local Sync Directory and Authentication & Session)
    [ObservableProperty]
    private string _quotaLimitText = "—";

    [ObservableProperty]
    private string _activeDiskUsedText = "—";

    [ObservableProperty]
    private string _snapshotsUsedText = "—";

    [ObservableProperty]
    private string _versionHistoryUsedText = "—";

    [ObservableProperty]
    private string _trashUsedText = "—";

    [ObservableProperty]
    private string _totalDiskUsedText = "—";

    private static readonly IBrush QuotaNormalBrush = Brush.Parse("#3B82F6");
    private static readonly IBrush QuotaOverLimitBrush = Brush.Parse("#EF4444");

    [ObservableProperty]
    private bool _hasQuotaLimit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuotaBarForeground))]
    private bool _isOverQuota;

    public IBrush QuotaBarForeground => IsOverQuota ? QuotaOverLimitBrush : QuotaNormalBrush;

    [ObservableProperty]
    private double _quotaUsagePercent;

    [ObservableProperty]
    private bool _isLoadingStorageQuota;

    public bool IsStorageQuotaAvailable => Login.IsLoggedIn && Connection.IsConnected;

    [RelayCommand]
    public async Task RefreshStorageQuotaAsync()
    {
        OnPropertyChanged(nameof(IsStorageQuotaAvailable));
        if (!Login.IsLoggedIn || !Connection.IsConnected)
        {
            ClearStorageQuotaDisplay();
            return;
        }

        IsLoadingStorageQuota = true;
        try
        {
            var info = await Api.GetStorageInfoAsync();
            var totalUsed = info.ActiveUsedSpace + info.SnapshotsUsedSpace + info.OtherUsedSpace;
            if (totalUsed == 0 && info.UsedSpace > 0 && info.ActiveUsedSpace == 0 && info.SnapshotsUsedSpace == 0)
            {
                totalUsed = info.UsedSpace;
            }

            QuotaLimitText = info.Quota.HasValue ? SnapshotsViewModel.FormatBytes(info.Quota.Value) : "Unlimited";
            ActiveDiskUsedText = SnapshotsViewModel.FormatBytes(info.ActiveUsedSpace);
            SnapshotsUsedText = SnapshotsViewModel.FormatBytes(info.SnapshotsUsedSpace);
            VersionHistoryUsedText = SnapshotsViewModel.FormatBytes(info.VersionHistoryUsedSpace);
            TrashUsedText = SnapshotsViewModel.FormatBytes(info.TrashUsedSpace);
            TotalDiskUsedText = SnapshotsViewModel.FormatBytes(totalUsed);
            HasQuotaLimit = info.Quota.HasValue && info.Quota.Value > 0;
            IsOverQuota = HasQuotaLimit && totalUsed > info.Quota!.Value;
            QuotaUsagePercent = HasQuotaLimit
                ? Math.Clamp((double)totalUsed / info.Quota!.Value * 100.0, 0.0, 100.0)
                : 0.0;
        }
        catch
        {
            // Keep last known values or dashes if server unreachable
        }
        finally
        {
            IsLoadingStorageQuota = false;
        }
    }

    private void ClearStorageQuotaDisplay()
    {
        QuotaLimitText = "—";
        ActiveDiskUsedText = "—";
        SnapshotsUsedText = "—";
        VersionHistoryUsedText = "—";
        TrashUsedText = "—";
        TotalDiskUsedText = "—";
        HasQuotaLimit = false;
        IsOverQuota = false;
        QuotaUsagePercent = 0.0;
    }

    [ObservableProperty]
    private bool _isServerUnreachable;

    [ObservableProperty]
    private string _syncStatusSummary = "Ready";

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    private string _progressItem = string.Empty;

    [ObservableProperty]
    private DateTime? _lastSuccessfulSyncUtc;

    [ObservableProperty]
    private string _lastSyncText = "Never";

    [ObservableProperty]
    private bool _areAllFilesInSync;

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Name))
            {
                return Name.Trim();
            }

            var url = Connection?.ServerUrl ?? Api.ServerUrl;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            }

            return string.IsNullOrWhiteSpace(url) ? $"Account {Id}" : url;
        }
    }

    public string FolderSubtitle => !string.IsNullOrWhiteSpace(Folder.SelectedFolderPath)
        ? Folder.SelectedFolderPath!
        : "No sync folder selected";

    public bool IsReadyForSync => IsEnabled && Connection.IsConnected && Login.IsLoggedIn && Folder.IsFolderSelected;

    public IBrush StatusBrush
    {
        get
        {
            if (!IsEnabled) return DisabledBrush;
            if (!Connection.IsConnected) return ServerNotFoundBrush;
            if (!Login.IsLoggedIn) return ServerFoundNotLoggedInBrush;
            if (IsPaused) return ServerFoundNotLoggedInBrush;
            return SignedInBrush;
        }
    }

    public string StatusToolTip
    {
        get
        {
            if (!IsEnabled) return $"{DisplayName} — Disabled";
            if (!Connection.IsConnected)
            {
                if (!_networkConnectivity.IsNetworkAvailable)
                    return $"{DisplayName} — Network offline";
                return IsServerUnreachable
                    ? $"{DisplayName} — Server unreachable"
                    : $"{DisplayName} — Server not found";
            }
            if (!Login.IsLoggedIn) return $"{DisplayName} — Server online, not signed in";
            if (IsPaused) return $"{DisplayName} — Paused";
            return !string.IsNullOrWhiteSpace(Login.LoggedInUserText)
                ? $"{DisplayName} — Connected as {Login.LoggedInUserText}"
                : $"{DisplayName} — Connected and signed in";
        }
    }

    private static readonly IBrush DisabledBrush = Brush.Parse("#6B7280");
    private static readonly IBrush ServerNotFoundBrush = Brush.Parse("#EF4444");
    private static readonly IBrush ServerFoundNotLoggedInBrush = Brush.Parse("#F59E0B");
    private static readonly IBrush SignedInBrush = Brush.Parse("#10B981");

    public AccountViewModel(
        AccountConfig config,
        ISecretStore secretStore,
        IAccountApiFactory apiFactory,
        IClientActivityService sharedActivityService,
        ConflictPromptViewModel sharedConflictPrompt,
        INetworkConnectivityService networkConnectivity,
        Func<GlobalSyncSettingsSnapshot> getGlobalSyncSettings,
        Func<AccountViewModel, string, string?> validateFolderOverlap,
        Func<Task> onConfigChanged,
        Action<AccountViewModel> onStateChanged,
        Action<AccountViewModel> onSyncCompleted,
        string? baseLogsDirectory = null,
        AccountApiBundle? prebuiltApiBundle = null,
        BackoffRetryPolicy? backoffPolicy = null,
        ILoggerFactory? loggerFactoryOverride = null,
        ConnectionCheckViewModel? prebuiltConnection = null,
        LoginViewModel? prebuiltLogin = null,
        FolderSelectionViewModel? prebuiltFolder = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(apiFactory);
        ArgumentNullException.ThrowIfNull(sharedActivityService);
        ArgumentNullException.ThrowIfNull(sharedConflictPrompt);

        Id = string.IsNullOrWhiteSpace(config.Id) ? Guid.NewGuid().ToString("N")[..12] : config.Id;
        _name = config.Name ?? string.Empty;
        _allowUntrustedCertificates = config.AllowUntrustedCertificates;
        _isEnabled = config.IsEnabled;
        _isPaused = config.IsPaused;

        _networkConnectivity = networkConnectivity ?? throw new ArgumentNullException(nameof(networkConnectivity));
        _getGlobalSyncSettings = getGlobalSyncSettings ?? throw new ArgumentNullException(nameof(getGlobalSyncSettings));
        _validateFolderOverlap = validateFolderOverlap ?? throw new ArgumentNullException(nameof(validateFolderOverlap));
        _onConfigChanged = onConfigChanged ?? throw new ArgumentNullException(nameof(onConfigChanged));
        _onStateChanged = onStateChanged ?? throw new ArgumentNullException(nameof(onStateChanged));
        _onSyncCompleted = onSyncCompleted ?? throw new ArgumentNullException(nameof(onSyncCompleted));

        // Per-account rolling daily log file: Logs/<account-slug>/app-yyyy-MM-dd.log
        if (loggerFactoryOverride != null)
        {
            _accountLoggerFactory = loggerFactoryOverride;
            _ownsLoggerFactory = false;
            var accountLogsDir = ClientFileLoggerProvider.GetAccountLogsDirectory(config.GetLogSlug(), baseLogsDirectory);
            _currentLogFilePath = ClientFileLoggerProvider.GetCurrentLogFilePath(accountLogsDir);
        }
        else
        {
            var accountLogsDir = ClientFileLoggerProvider.GetAccountLogsDirectory(config.GetLogSlug(), baseLogsDirectory);
            _accountFileLoggerProvider = new ClientFileLoggerProvider(accountLogsDir);
            _currentLogFilePath = _accountFileLoggerProvider.GetCurrentLogPath();
            _accountLoggerFactory = LoggerFactory.Create(builder =>
            {
                builder.AddProvider(_accountFileLoggerProvider);
                builder.SetMinimumLevel(LogLevel.Information);
            });
            _ownsLoggerFactory = true;
        }

        _apiBundle = prebuiltApiBundle ?? apiFactory.Create(
            Id,
            config.ServerUrl,
            () => AllowUntrustedCertificates,
            _accountLoggerFactory);

        if (!string.IsNullOrWhiteSpace(config.ServerUrl))
        {
            _apiBundle.Api.ServerUrl = config.ServerUrl.Trim().TrimEnd('/');
        }

        BackoffPolicy = backoffPolicy ?? new BackoffRetryPolicy();
        _scopedActivityService = new ScopedClientActivityService(sharedActivityService, () => Id, () => DisplayName);
        _scopedConflictPrompt = new ScopedConflictPromptHandler(sharedConflictPrompt, () => DisplayName);

        Connection = prebuiltConnection ?? new ConnectionCheckViewModel(
            _apiBundle.Api,
            secretStore: null,
            settingsManager: null,
            onServerUrlSaved: async newUrl =>
            {
                OnPropertyChanged(nameof(DisplayName));
                await _onConfigChanged();
                _onStateChanged(this);
            });
        if (prebuiltConnection == null)
        {
            Connection.ServerUrl = _apiBundle.Api.ServerUrl;
        }

        Login = prebuiltLogin ?? new LoginViewModel(_apiBundle.Api, _apiBundle.TokenManager, settingsManager: null);

        Folder = prebuiltFolder ?? new FolderSelectionViewModel(
            secretStore,
            validateFolder: path => _validateFolderOverlap(this, path),
            onFolderSaved: async newPath =>
            {
                NewSyncFolderInput = newPath;
                OnPropertyChanged(nameof(FolderSubtitle));
                await _onConfigChanged();
                _onStateChanged(this);
            });
        if (prebuiltFolder == null)
        {
            Folder.InitializeFromPath(config.SyncFolderPath);
        }
        _newSyncFolderInput = Folder.SelectedFolderPath ?? config.SyncFolderPath ?? string.Empty;

        WireSubViewModelEvents();
    }

    private void WireSubViewModelEvents()
    {
        Connection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Connection.IsConnected))
            {
                OnPropertyChanged(nameof(StatusBrush));
                OnPropertyChanged(nameof(StatusToolTip));
                OnPropertyChanged(nameof(IsReadyForSync));
                OnPropertyChanged(nameof(IsStorageQuotaAvailable));

                if (Connection.IsConnected)
                {
                    IsServerUnreachable = false;
                    BackoffPolicy.Reset();
                    if (_lastReportedConnected == false)
                    {
                        _scopedActivityService.LogActivity("Connection re-established", "Connection");
                    }
                }
                else
                {
                    if (_networkConnectivity.IsNetworkAvailable)
                    {
                        IsServerUnreachable = true;
                    }
                    if (!BackoffPolicy.IsInBackoff)
                    {
                        BackoffPolicy.RecordFailure();
                    }
                    if (_lastReportedConnected == true)
                    {
                        _scopedActivityService.LogActivity(
                            _networkConnectivity.IsNetworkAvailable ? "Server unreachable" : "Connection lost",
                            "Connection");
                    }
                }

                _lastReportedConnected = Connection.IsConnected;

                if (!_isInitializing && Connection.IsConnected && IsEnabled && Coordinator == null && Login.IsLoggedIn && Folder.IsFolderSelected)
                {
                    RebuildCoordinator();
                }

                _onStateChanged(this);
            }
            else if (e.PropertyName == nameof(Connection.IsServerUnreachable))
            {
                IsServerUnreachable = Connection.IsServerUnreachable;
                OnPropertyChanged(nameof(StatusToolTip));
                _onStateChanged(this);
            }
            else if (e.PropertyName == nameof(Connection.ServerUrl))
            {
                if (!string.IsNullOrWhiteSpace(Connection.ServerUrl))
                {
                    Api.ServerUrl = Connection.ServerUrl.Trim().TrimEnd('/');
                }
                OnPropertyChanged(nameof(DisplayName));
                _onStateChanged(this);
            }
        };

        Login.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Login.IsLoggedIn) || e.PropertyName == nameof(Login.LoggedInUserText))
            {
                OnPropertyChanged(nameof(StatusBrush));
                OnPropertyChanged(nameof(StatusToolTip));
                OnPropertyChanged(nameof(IsReadyForSync));
                OnPropertyChanged(nameof(IsStorageQuotaAvailable));
                if (!Login.IsLoggedIn)
                {
                    ClearStorageQuotaDisplay();
                }
            }

            if (e.PropertyName == nameof(Login.IsLoggedIn))
            {
                if (Login.IsLoggedIn)
                {
                    var username = !string.IsNullOrWhiteSpace(Login.LoggedInUsername) ? Login.LoggedInUsername : Login.Username;
                    if (string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(Login.LoggedInUserText))
                    {
                        var idx = Login.LoggedInUserText.IndexOf(" (", StringComparison.Ordinal);
                        username = idx > 0 ? Login.LoggedInUserText[..idx] : Login.LoggedInUserText;
                    }
                    if (string.IsNullOrWhiteSpace(username)) username = "User";

                    _scopedActivityService.LogActivity($"Logged in as {username}", "Auth");

                    if (!_isInitializing)
                    {
                        if (!Connection.IsConnected)
                        {
                            _ = Connection.CheckConnectionAsync();
                        }
                        if (IsEnabled && Folder.IsFolderSelected)
                        {
                            RebuildCoordinator();
                        }
                    }
                }
                else
                {
                    _scopedActivityService.LogActivity("Logged out", "Auth");
                    Coordinator?.Dispose();
                    Coordinator = null;
                    IsSynchronizing = false;
                    SyncStatusSummary = "Sign in to sync.";
                }

                _onStateChanged(this);
            }
        };

        Folder.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Folder.SelectedFolderPath))
            {
                if (!ShowFolderChangeConfirmation)
                {
                    NewSyncFolderInput = Folder.SelectedFolderPath ?? string.Empty;
                }
                OnPropertyChanged(nameof(FolderSubtitle));
                OnPropertyChanged(nameof(IsReadyForSync));

                if (!_isInitializing && IsEnabled && Folder.IsFolderSelected && Login.IsLoggedIn)
                {
                    RebuildCoordinator();
                }

                _onStateChanged(this);
            }
        };
    }

    public async Task InitializeAsync()
    {
        _isInitializing = true;
        try
        {
            await Connection.CheckConnectionAsync();
            await Login.InitializeSessionAsync(fetchDevicesFromServer: Connection.IsConnected);
            if (!string.IsNullOrWhiteSpace(Api.ServerUrl))
            {
                Connection.ServerUrl = Api.ServerUrl;
            }
        }
        finally
        {
            _isInitializing = false;
        }

        if (!IsEnabled)
        {
            SyncStatusSummary = "Disabled";
        }
        else if (Login.IsLoggedIn && Folder.IsFolderSelected)
        {
            RebuildCoordinator();
        }
        else if (!Login.IsLoggedIn)
        {
            SyncStatusSummary = "Sign in to sync.";
        }
        else
        {
            SyncStatusSummary = "Select a sync folder.";
        }

        _onStateChanged(this);
    }

    public void RebuildCoordinator()
    {
        if (_isDisposed || !IsEnabled || !Login.IsLoggedIn || !Folder.IsFolderSelected || string.IsNullOrWhiteSpace(Folder.SelectedFolderPath))
        {
            return;
        }

        try
        {
            Coordinator?.Dispose();

            var globalSettings = _getGlobalSyncSettings();
            var deviceId = Login.DeviceId ?? Environment.MachineName;

            Coordinator = new SyncCoordinator(
                api: Api,
                localFolderPath: Folder.SelectedFolderPath,
                deviceId: deviceId,
                policy: globalSettings.ConflictPolicy,
                promptHandler: _scopedConflictPrompt,
                loggerFactory: _accountLoggerFactory,
                backoffPolicy: BackoffPolicy,
                activityService: _scopedActivityService);

            Coordinator.ProgressChanged += (_, e) =>
            {
                RunOnUi(() =>
                {
                    ProgressPercentage = e.Percentage;
                    ProgressItem = e.CurrentItem;
                    SyncStatusSummary = $"Syncing: {e.ProcessedItems}/{e.TotalItems} items ({e.Percentage:0}%)";
                    _onStateChanged(this);
                });
            };

            Coordinator.SyncCompleted += (_, e) =>
            {
                RunOnUi(() =>
                {
                    if (!Login.IsLoggedIn) return;

                    IsSynchronizing = false;
                    if (e.Result.Success)
                    {
                        LastSuccessfulSyncUtc = DateTime.UtcNow;
                        LastSyncText = LastSuccessfulSyncUtc.Value.ToString("HH:mm:ss 'UTC'");
                        Connection.IsConnected = true;
                        IsServerUnreachable = false;
                        BackoffPolicy.Reset();
                        SyncStatusSummary = $"In Sync ({e.Result.ItemsProcessed} items, {e.Result.Duration.TotalSeconds:0.#}s)";
                    }
                    else
                    {
                        if (e.Result.ErrorMessage != null &&
                            e.Result.ErrorMessage.StartsWith("Server unreachable", StringComparison.OrdinalIgnoreCase))
                        {
                            Connection.IsConnected = false;
                            IsServerUnreachable = true;
                        }
                        SyncStatusSummary = $"Sync error: {e.Result.ErrorMessage}";
                    }

                    _onSyncCompleted(this);
                    _onStateChanged(this);
                });
            };

            Coordinator.StartBackgroundSync(
                periodicInterval: TimeSpan.FromSeconds(globalSettings.SyncIntervalSeconds),
                cooldown: TimeSpan.FromSeconds(globalSettings.UpdateCooldownSeconds),
                maxWait: TimeSpan.FromSeconds(globalSettings.MaxWaitSeconds));

            if (IsPaused)
            {
                _ = Coordinator.PauseAsync();
                SyncStatusSummary = "Sync paused.";
            }
            else
            {
                SyncStatusSummary = "Background sync active.";
                _ = Coordinator.RunSyncAsync();
            }
        }
        catch (Exception ex)
        {
            SyncStatusSummary = $"Coordinator init error: {ex.Message}";
        }

        _onStateChanged(this);
    }

    public void ApplyGlobalSyncSettings(GlobalSyncSettingsSnapshot snapshot)
    {
        if (Coordinator == null) return;
        Coordinator.Policy = snapshot.ConflictPolicy;
        Coordinator.CooldownDuration = TimeSpan.FromSeconds(snapshot.UpdateCooldownSeconds);
        Coordinator.MaxWaitDuration = TimeSpan.FromSeconds(snapshot.MaxWaitSeconds);
    }

    [RelayCommand]
    public async Task SyncNowAsync()
    {
        if (!IsEnabled || IsPaused)
        {
            return;
        }

        BackoffPolicy.Reset();

        if (Coordinator == null)
        {
            RebuildCoordinator();
        }

        if (Coordinator == null)
        {
            SyncStatusSummary = "Complete setup before syncing.";
            _onStateChanged(this);
            return;
        }

        if (!Connection.IsConnected)
        {
            await Connection.CheckConnectionAsync();
        }

        IsSynchronizing = true;
        SyncStatusSummary = "Starting sync run...";
        ProgressPercentage = 0;
        ProgressItem = string.Empty;
        _onStateChanged(this);

        try
        {
            var result = await Coordinator.RunSyncAsync();
            if (result.Success)
            {
                SyncStatusSummary = $"Sync completed ({result.ItemsProcessed} items).";
                if (result.ItemsProcessed == 0)
                {
                    _scopedActivityService.LogActivity("Sync successful", "Sync");
                }
            }
            else
            {
                SyncStatusSummary = $"Sync ended: {result.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            SyncStatusSummary = $"Sync error: {ex.Message}";
        }
        finally
        {
            IsSynchronizing = false;
            _onStateChanged(this);
        }
    }

    [RelayCommand]
    public async Task TogglePauseResumeAsync()
    {
        await SetPausedAsync(!IsPaused);
    }

    public async Task SetPausedAsync(bool paused)
    {
        if (IsPaused == paused && Coordinator != null)
        {
            return;
        }

        IsPaused = paused;
        if (Coordinator != null)
        {
            if (paused)
            {
                await Coordinator.PauseAsync();
                SyncStatusSummary = "Sync paused.";
                _scopedActivityService.LogActivity("Sync paused", "Sync");
            }
            else
            {
                await Coordinator.ResumeAsync();
                SyncStatusSummary = "Sync resumed.";
                _scopedActivityService.LogActivity("Sync resumed", "Sync");
            }
        }
        else
        {
            SyncStatusSummary = paused ? "Sync paused." : (IsEnabled ? "Ready" : "Disabled");
        }

        await _onConfigChanged();
        _onStateChanged(this);
    }

    [RelayCommand]
    public void ToggleEnabled()
    {
        IsEnabled = !IsEnabled;
    }

    public async Task TriggerReconnectAsync()
    {
        if (_isDisposed || _isReconnecting || !IsEnabled) return;
        _isReconnecting = true;
        try
        {
            await Connection.CheckConnectionAsync();
            if (Connection.IsConnected)
            {
                IsServerUnreachable = false;
                BackoffPolicy.Reset();
                if (Coordinator != null && !IsPaused && !IsSynchronizing)
                {
                    _ = Coordinator.RunSyncAsync();
                }
            }
            else
            {
                if (_networkConnectivity.IsNetworkAvailable)
                {
                    IsServerUnreachable = true;
                }
                BackoffPolicy.RecordFailure();
            }
        }
        catch
        {
            BackoffPolicy.RecordFailure();
        }
        finally
        {
            _isReconnecting = false;
            _onStateChanged(this);
        }
    }

    [RelayCommand]
    public void RequestChangeFolder()
    {
        FolderStatusMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(NewSyncFolderInput))
        {
            FolderStatusMessage = "Please enter a valid directory path.";
            return;
        }

        var fullPath = Path.GetFullPath(NewSyncFolderInput.Trim());
        if (!Directory.Exists(fullPath))
        {
            FolderStatusMessage = "Specified folder does not exist.";
            return;
        }

        var overlapError = _validateFolderOverlap(this, fullPath);
        if (!string.IsNullOrWhiteSpace(overlapError))
        {
            FolderStatusMessage = overlapError;
            return;
        }

        if (string.Equals(fullPath, Folder.SelectedFolderPath, StringComparison.OrdinalIgnoreCase))
        {
            FolderStatusMessage = "Folder is already set to this path.";
            return;
        }

        if (string.IsNullOrWhiteSpace(Folder.SelectedFolderPath))
        {
            _ = ConfirmChangeFolderAsync();
            return;
        }

        ShowFolderChangeConfirmation = true;
    }

    [RelayCommand]
    public async Task ConfirmChangeFolderAsync()
    {
        var fullPath = Path.GetFullPath(NewSyncFolderInput.Trim());
        await Folder.SaveAndSetFolderPathAsync(fullPath);
        ShowFolderChangeConfirmation = false;
        if (!string.IsNullOrWhiteSpace(Folder.ErrorMessage))
        {
            FolderStatusMessage = Folder.ErrorMessage;
        }
        else
        {
            FolderStatusMessage = $"Sync folder set to: {fullPath}";
        }
    }

    [RelayCommand]
    public void CancelChangeFolder()
    {
        ShowFolderChangeConfirmation = false;
        NewSyncFolderInput = Folder.SelectedFolderPath ?? string.Empty;
    }

    [RelayCommand]
    public void OpenLogFile()
    {
        OpenLogStatus = null;
        if (_accountFileLoggerProvider != null)
        {
            CurrentLogFilePath = _accountFileLoggerProvider.GetCurrentLogPath();
        }

        try
        {
            var dir = Path.GetDirectoryName(CurrentLogFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            if (!string.IsNullOrWhiteSpace(CurrentLogFilePath) && !File.Exists(CurrentLogFilePath))
            {
                File.WriteAllText(CurrentLogFilePath, string.Empty);
            }
        }
        catch { }

        var success = !string.IsNullOrWhiteSpace(CurrentLogFilePath) &&
                      ClientSettingsManager.OpenSettingsFileInDefaultViewer(CurrentLogFilePath);
        OpenLogStatus = success
            ? "Account log file opened in default viewer."
            : $"Log file path: {CurrentLogFilePath}";
    }

    public AccountConfig ToConfig()
    {
        return new AccountConfig
        {
            Id = Id,
            Name = Name?.Trim() ?? string.Empty,
            ServerUrl = (Connection.ServerUrl ?? Api.ServerUrl ?? "http://localhost:5000").Trim().TrimEnd('/'),
            AllowUntrustedCertificates = AllowUntrustedCertificates,
            SyncFolderPath = Folder.SelectedFolderPath,
            IsEnabled = IsEnabled,
            IsPaused = IsPaused
        };
    }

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

    public override string ToString() => DisplayName;

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try { Coordinator?.Dispose(); } catch { }
        Coordinator = null;
        try { _apiBundle.Dispose(); } catch { }
        if (_ownsLoggerFactory)
        {
            try { _accountLoggerFactory?.Dispose(); } catch { }
            try { _accountFileLoggerProvider?.Dispose(); } catch { }
        }
    }
}
