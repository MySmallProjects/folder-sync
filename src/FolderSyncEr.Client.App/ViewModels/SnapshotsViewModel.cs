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
using FolderSyncEr.Contracts;

namespace FolderSyncEr.Client.App.ViewModels;

public sealed record SnapshotAccountContext(
    IFileSyncApi? Api,
    bool IsEnabled,
    bool IsConnected,
    bool IsLoggedIn,
    bool IsSyncedWithServer,
    bool IsSynchronizing,
    Func<Task>? RequestSyncAsync = null,
    Func<Task>? RefreshStorageQuotaAsync = null,
    IClientActivityService? ActivityService = null,
    string? AccountId = null,
    string? AccountLabel = null
);

public sealed class SnapshotFolderItemViewModel
{
    public string FolderPath { get; }
    public int SnapshotCount { get; }
    public long TotalSnapshotBytes { get; }
    public bool IsFolderDeleted { get; }
    public DateTime? LatestSnapshotUtc { get; }

    public bool HasSnapshots => SnapshotCount > 0;
    public string SnapshotCountText => SnapshotCount.ToString();
    public string TotalSnapshotSizeText => SnapshotsViewModel.FormatBytes(TotalSnapshotBytes);
    public string FolderBadgeText => IsFolderDeleted ? "Deleted" : string.Empty;

    public SnapshotFolderItemViewModel(SnapshotFolderDto dto)
    {
        FolderPath = dto.FolderPath;
        SnapshotCount = dto.SnapshotCount;
        TotalSnapshotBytes = dto.TotalSnapshotBytes;
        IsFolderDeleted = dto.IsFolderDeleted;
        LatestSnapshotUtc = dto.LatestSnapshotUtc;
    }
}

public sealed class SnapshotItemViewModel
{
    public string Id { get; }
    public string FolderPath { get; }
    public string Name { get; }
    public int SequenceNumber { get; }
    public int FileCount { get; }
    public int DirectoryCount { get; }
    public long LogicalSizeBytes { get; }
    public long ExclusiveSizeBytes { get; }
    public DateTime CreatedUtc { get; }
    public string? CreatedByDeviceId { get; }
    public string? CreatedByDeviceName { get; }

    public string SequenceLabel => $"#{SequenceNumber}";
    public string CreatedLocalText => CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string CreatedUtcToolTip => CreatedUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
    public string DeviceDisplay => !string.IsNullOrWhiteSpace(CreatedByDeviceName)
        ? CreatedByDeviceName
        : (!string.IsNullOrWhiteSpace(CreatedByDeviceId) ? CreatedByDeviceId : "Unknown device");
    public string ContentsSummary => $"{FileCount} file(s), {DirectoryCount} folder(s)";
    public string LogicalSizeText => SnapshotsViewModel.FormatBytes(LogicalSizeBytes);
    public string ExclusiveSizeText => SnapshotsViewModel.FormatBytes(ExclusiveSizeBytes);

    public SnapshotItemViewModel(SnapshotDto dto)
    {
        Id = dto.Id;
        FolderPath = dto.FolderPath;
        Name = dto.Name;
        SequenceNumber = dto.SequenceNumber;
        FileCount = dto.FileCount;
        DirectoryCount = dto.DirectoryCount;
        LogicalSizeBytes = dto.LogicalSizeBytes;
        ExclusiveSizeBytes = dto.ExclusiveSizeBytes;
        CreatedUtc = DateTime.SpecifyKind(dto.CreatedUtc, DateTimeKind.Utc);
        CreatedByDeviceId = dto.CreatedByDeviceId;
        CreatedByDeviceName = dto.CreatedByDeviceName;
    }
}

public partial class SnapshotsViewModel : ViewModelBase
{
    public const int MaxSnapshotNameLength = 100;

    private static readonly IBrush StatusSuccessBrush = Brush.Parse("#34D399");
    private static readonly IBrush StatusErrorBrush = Brush.Parse("#F87171");

    private readonly Func<SnapshotAccountContext?> _getContext;
    private Func<Task>? _pendingConfirmAction;
    private CancellationTokenSource? _refreshCts;

    /// <summary>
    /// Optional UI callback injected by the view to pick a destination path for saving a snapshot ZIP.
    /// </summary>
    public Func<string, Task<string?>>? PickSaveZipPathAsync { get; set; }

    [ObservableProperty]
    private ObservableCollection<SnapshotFolderItemViewModel> _folders = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelOpen))]
    [NotifyPropertyChangedFor(nameof(CanTakeSnapshot))]
    [NotifyPropertyChangedFor(nameof(CanDeleteAllSnapshots))]
    [NotifyPropertyChangedFor(nameof(SelectedFolderHeader))]
    [NotifyPropertyChangedFor(nameof(SelectedFolderCostText))]
    private SnapshotFolderItemViewModel? _selectedFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSnapshotsInFolder))]
    [NotifyPropertyChangedFor(nameof(CanDeleteAllSnapshots))]
    private ObservableCollection<SnapshotItemViewModel> _snapshots = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSnapshot))]
    [NotifyPropertyChangedFor(nameof(CanRestoreSelected))]
    [NotifyPropertyChangedFor(nameof(CanDeleteOrExportSelected))]
    private SnapshotItemViewModel? _selectedSnapshot;

    [ObservableProperty]
    private string _editSnapshotName = string.Empty;

    [ObservableProperty]
    private bool _isCreatePromptVisible;

    [ObservableProperty]
    private string _newSnapshotName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTakeSnapshot))]
    [NotifyPropertyChangedFor(nameof(CanRestoreSelected))]
    [NotifyPropertyChangedFor(nameof(CanDeleteAllSnapshots))]
    [NotifyPropertyChangedFor(nameof(CanDeleteOrExportSelected))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isLoadingFolders;

    [ObservableProperty]
    private bool _isLoadingSnapshots;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotSyncedBanner))]
    [NotifyPropertyChangedFor(nameof(CanTakeSnapshot))]
    [NotifyPropertyChangedFor(nameof(CanRestoreSelected))]
    private bool _isSyncedWithServer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotSyncedBanner))]
    private bool _isTabAvailable;

    [ObservableProperty]
    private string _notSyncedMessage = "Folder must be synced with the server before creating or restoring a snapshot.";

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

    public bool IsPanelOpen => SelectedFolder != null;
    public bool HasSnapshotsInFolder => Snapshots.Count > 0;
    public bool HasSelectedSnapshot => SelectedSnapshot != null;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public IBrush StatusBrush => IsStatusError ? StatusErrorBrush : StatusSuccessBrush;
    public bool ShowNotSyncedBanner => IsTabAvailable && !IsSyncedWithServer;

    public string SelectedFolderHeader => SelectedFolder == null
        ? string.Empty
        : (SelectedFolder.IsFolderDeleted ? $"{SelectedFolder.FolderPath} (Deleted)" : SelectedFolder.FolderPath);

    public string SelectedFolderCostText => SelectedFolder == null
        ? "0 B"
        : SelectedFolder.TotalSnapshotSizeText;

    public bool CanTakeSnapshot => IsTabAvailable && IsSyncedWithServer && !IsBusy && SelectedFolder != null && !SelectedFolder.IsFolderDeleted;
    public bool CanRestoreSelected => IsTabAvailable && IsSyncedWithServer && !IsBusy && SelectedSnapshot != null;
    public bool CanDeleteOrExportSelected => IsTabAvailable && !IsBusy && SelectedSnapshot != null;
    public bool CanDeleteAllSnapshots => IsTabAvailable && !IsBusy && SelectedFolder != null && Snapshots.Count > 0;

    public SnapshotsViewModel(Func<SnapshotAccountContext?> getContext)
    {
        _getContext = getContext;
    }

    partial void OnSelectedFolderChanged(SnapshotFolderItemViewModel? value)
    {
        SelectedSnapshot = null;
        IsCreatePromptVisible = false;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;

        if (value != null)
        {
            _ = LoadSnapshotsForSelectedFolderAsync();
        }
        else
        {
            Snapshots = new ObservableCollection<SnapshotItemViewModel>();
        }
    }

    partial void OnSelectedSnapshotChanged(SnapshotItemViewModel? value)
    {
        EditSnapshotName = value?.Name ?? string.Empty;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
    }

    public void UpdateAvailabilityFromContext()
    {
        var ctx = _getContext();
        var available = ctx != null && ctx.Api != null && ctx.IsEnabled && ctx.IsConnected && ctx.IsLoggedIn;
        IsTabAvailable = available;
        IsSyncedWithServer = available && ctx!.IsSyncedWithServer && !ctx.IsSynchronizing;

        if (!available)
        {
            NotSyncedMessage = "Snapshots are unavailable while offline or when the account is disabled.";
        }
        else if (ctx!.IsSynchronizing)
        {
            NotSyncedMessage = "Sync is currently in progress. Wait for sync to finish before creating or restoring a snapshot.";
        }
        else if (!ctx.IsSyncedWithServer)
        {
            NotSyncedMessage = "Local files are not fully synced with the server. Sync first before creating or restoring a snapshot.";
        }
    }

    public void ResetForAccountSwitch()
    {
        CancelInFlightRefresh();
        SelectedFolder = null;
        SelectedSnapshot = null;
        Folders = new ObservableCollection<SnapshotFolderItemViewModel>();
        Snapshots = new ObservableCollection<SnapshotItemViewModel>();
        IsCreatePromptVisible = false;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
        StatusMessage = string.Empty;
        UpdateAvailabilityFromContext();
    }

    [RelayCommand]
    public void ClosePanel()
    {
        SelectedFolder = null;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        UpdateAvailabilityFromContext();
        var ctx = _getContext();
        if (ctx?.Api == null || !IsTabAvailable)
        {
            Folders = new ObservableCollection<SnapshotFolderItemViewModel>();
            Snapshots = new ObservableCollection<SnapshotItemViewModel>();
            SelectedFolder = null;
            return;
        }

        CancelInFlightRefresh();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var ct = cts.Token;

        var previousFolderPath = SelectedFolder?.FolderPath;
        IsLoadingFolders = true;
        try
        {
            var folderDtos = await ctx.Api.ListSnapshotFoldersAsync(ct);
            if (ct.IsCancellationRequested) return;

            var items = folderDtos.Select(d => new SnapshotFolderItemViewModel(d)).ToList();
            Folders = new ObservableCollection<SnapshotFolderItemViewModel>(items);

            if (!string.IsNullOrEmpty(previousFolderPath))
            {
                var match = items.FirstOrDefault(f => string.Equals(f.FolderPath, previousFolderPath, StringComparison.OrdinalIgnoreCase));
                SelectedFolder = match;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatus($"Failed to load folders: {ex.Message}", isError: true);
        }
        finally
        {
            IsLoadingFolders = false;
        }
    }

    public async Task LoadSnapshotsForSelectedFolderAsync()
    {
        var folder = SelectedFolder;
        var ctx = _getContext();
        if (folder == null || ctx?.Api == null || !IsTabAvailable)
        {
            Snapshots = new ObservableCollection<SnapshotItemViewModel>();
            return;
        }

        var previousSnapId = SelectedSnapshot?.Id;
        IsLoadingSnapshots = true;
        try
        {
            var dtos = await ctx.Api.ListFolderSnapshotsAsync(folder.FolderPath);
            var items = dtos.Select(d => new SnapshotItemViewModel(d)).ToList();
            Snapshots = new ObservableCollection<SnapshotItemViewModel>(items);

            if (!string.IsNullOrEmpty(previousSnapId))
            {
                SelectedSnapshot = items.FirstOrDefault(s => s.Id == previousSnapId);
            }
            OnPropertyChanged(nameof(HasSnapshotsInFolder));
            OnPropertyChanged(nameof(CanDeleteAllSnapshots));
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to load snapshots: {ex.Message}", isError: true);
        }
        finally
        {
            IsLoadingSnapshots = false;
        }
    }

    [RelayCommand]
    public async Task SyncNowAsync()
    {
        var ctx = _getContext();
        if (ctx?.RequestSyncAsync == null) return;
        IsBusy = true;
        try
        {
            await ctx.RequestSyncAsync();
            UpdateAvailabilityFromContext();
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void BeginCreateSnapshot()
    {
        if (!CanTakeSnapshot) return;
        IsConfirmVisible = false;
        NewSnapshotName = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        IsCreatePromptVisible = true;
    }

    [RelayCommand]
    public void CancelCreateSnapshot()
    {
        IsCreatePromptVisible = false;
    }

    [RelayCommand]
    public async Task ConfirmCreateSnapshotAsync()
    {
        var ctx = _getContext();
        var folder = SelectedFolder;
        if (ctx?.Api == null || folder == null || !CanTakeSnapshot) return;

        var trimmed = (NewSnapshotName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            SetStatus("Please enter a snapshot name.", isError: true);
            return;
        }
        if (trimmed.Length > MaxSnapshotNameLength)
        {
            SetStatus($"Snapshot name must be {MaxSnapshotNameLength} characters or fewer.", isError: true);
            return;
        }

        IsBusy = true;
        try
        {
            var result = await ctx.Api.CreateSnapshotAsync(folder.FolderPath, trimmed);
            if (!result.IsSuccess || result.Value == null)
            {
                SetStatus(result.ErrorMessage ?? "Failed to create snapshot.", isError: true);
                return;
            }

            IsCreatePromptVisible = false;
            SetStatus($"Created snapshot '{result.Value.Name}' for '{folder.FolderPath}'.", isError: false);
            ctx.ActivityService?.LogActivity($"Created snapshot '{result.Value.Name}' of {folder.FolderPath}", "Snapshot", accountId: ctx.AccountId, accountLabel: ctx.AccountLabel);

            await RefreshAsync();
            if (ctx.RefreshStorageQuotaAsync != null)
            {
                await ctx.RefreshStorageQuotaAsync();
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to create snapshot: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RenameSelectedSnapshotAsync()
    {
        var ctx = _getContext();
        var snap = SelectedSnapshot;
        if (ctx?.Api == null || snap == null || !CanDeleteOrExportSelected) return;

        var trimmed = (EditSnapshotName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            SetStatus("Snapshot name cannot be empty.", isError: true);
            return;
        }
        if (trimmed.Length > MaxSnapshotNameLength)
        {
            SetStatus($"Snapshot name must be {MaxSnapshotNameLength} characters or fewer.", isError: true);
            return;
        }
        if (string.Equals(trimmed, snap.Name, StringComparison.Ordinal))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await ctx.Api.RenameSnapshotAsync(snap.Id, trimmed);
            if (!result.IsSuccess || result.Value == null)
            {
                SetStatus(result.ErrorMessage ?? "Failed to rename snapshot.", isError: true);
                return;
            }

            SetStatus($"Renamed snapshot to '{result.Value.Name}'.", isError: false);
            await LoadSnapshotsForSelectedFolderAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to rename snapshot: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RequestRestoreSelectedAsync()
    {
        var ctx = _getContext();
        var snap = SelectedSnapshot;
        if (ctx?.Api == null || snap == null || !CanRestoreSelected) return;

        IsBusy = true;
        try
        {
            var previewRes = await ctx.Api.GetSnapshotRestorePreviewAsync(snap.Id);
            if (!previewRes.IsSuccess || previewRes.Value == null)
            {
                SetStatus(previewRes.ErrorMessage ?? "Failed to preview restore.", isError: true);
                return;
            }

            var p = previewRes.Value;
            var lines = new List<string>
            {
                $"Restoring '{p.SnapshotName}' will overwrite all current files in '{p.FolderPath}' to match this snapshot.",
                $"Impact: {p.FilesToOverwrite} file(s) overwritten, {p.FilesToRestore} deleted file(s) restored, {p.FilesToRemove} newer file(s) removed."
            };

            if (p.SnapshotsToDelete.Count > 0)
            {
                lines.Add($"WARNING — The following newer snapshot(s) will be permanently deleted: {string.Join(", ", p.SnapshotsToDelete)}");
            }

            ConfirmTitle = $"Restore Snapshot '{p.SnapshotName}'?";
            ConfirmMessage = string.Join("\n\n", lines);
            _pendingConfirmAction = () => ExecuteRestoreSnapshotAsync(snap);
            IsConfirmVisible = true;
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to preview restore: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExecuteRestoreSnapshotAsync(SnapshotItemViewModel snap)
    {
        var ctx = _getContext();
        if (ctx?.Api == null) return;

        IsBusy = true;
        try
        {
            var res = await ctx.Api.RestoreSnapshotAsync(snap.Id);
            if (!res.IsSuccess || res.Value == null)
            {
                SetStatus(res.ErrorMessage ?? "Failed to restore snapshot.", isError: true);
                return;
            }

            var r = res.Value;
            SetStatus($"Restored '{snap.Name}': {r.FilesRestored} restored, {r.FilesRemoved} removed, {r.DeletedSnapshotsCount} newer snapshot(s) deleted.", isError: false);
            ctx.ActivityService?.LogActivity($"Restored snapshot '{snap.Name}' of {snap.FolderPath}", "Snapshot", accountId: ctx.AccountId, accountLabel: ctx.AccountLabel);

            await RefreshAsync();
            if (ctx.RefreshStorageQuotaAsync != null)
            {
                await ctx.RefreshStorageQuotaAsync();
            }
            if (ctx.RequestSyncAsync != null)
            {
                await ctx.RequestSyncAsync();
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to restore snapshot: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void RequestDeleteSelected()
    {
        var snap = SelectedSnapshot;
        if (snap == null || !CanDeleteOrExportSelected) return;

        ConfirmTitle = $"Delete Snapshot '{snap.Name}'?";
        ConfirmMessage = $"Removes this restore point and frees approximately {snap.ExclusiveSizeText}. Your current files will not be affected.";
        _pendingConfirmAction = () => ExecuteDeleteSnapshotAsync(snap);
        IsConfirmVisible = true;
    }

    private async Task ExecuteDeleteSnapshotAsync(SnapshotItemViewModel snap)
    {
        var ctx = _getContext();
        if (ctx?.Api == null) return;

        IsBusy = true;
        try
        {
            var res = await ctx.Api.DeleteSnapshotAsync(snap.Id);
            if (!res.IsSuccess || res.Value == null)
            {
                SetStatus(res.ErrorMessage ?? "Failed to delete snapshot.", isError: true);
                return;
            }

            SetStatus($"Deleted snapshot '{snap.Name}' (freed {FormatBytes(res.Value.FreedBytes)}).", isError: false);
            ctx.ActivityService?.LogActivity($"Deleted snapshot '{snap.Name}' of {snap.FolderPath}", "Snapshot", accountId: ctx.AccountId, accountLabel: ctx.AccountLabel);
            SelectedSnapshot = null;

            await RefreshAsync();
            if (ctx.RefreshStorageQuotaAsync != null)
            {
                await ctx.RefreshStorageQuotaAsync();
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to delete snapshot: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void RequestDeleteAll()
    {
        var folder = SelectedFolder;
        if (folder == null || !CanDeleteAllSnapshots) return;

        ConfirmTitle = $"Delete All Snapshots for '{folder.FolderPath}'?";
        ConfirmMessage = $"Permanently deletes all {Snapshots.Count} snapshot(s) for '{folder.FolderPath}' and frees approximately {folder.TotalSnapshotSizeText}. Your current files will not be affected.";
        _pendingConfirmAction = () => ExecuteDeleteAllSnapshotsAsync(folder);
        IsConfirmVisible = true;
    }

    private async Task ExecuteDeleteAllSnapshotsAsync(SnapshotFolderItemViewModel folder)
    {
        var ctx = _getContext();
        if (ctx?.Api == null) return;

        IsBusy = true;
        try
        {
            var res = await ctx.Api.DeleteAllSnapshotsAsync(folder.FolderPath);
            if (!res.IsSuccess || res.Value == null)
            {
                SetStatus(res.ErrorMessage ?? "Failed to delete snapshots.", isError: true);
                return;
            }

            SetStatus($"Deleted {res.Value.DeletedCount} snapshot(s) for '{folder.FolderPath}' (freed {FormatBytes(res.Value.FreedBytes)}).", isError: false);
            ctx.ActivityService?.LogActivity($"Deleted all snapshots of {folder.FolderPath}", "Snapshot", accountId: ctx.AccountId, accountLabel: ctx.AccountLabel);
            SelectedSnapshot = null;

            await RefreshAsync();
            if (ctx.RefreshStorageQuotaAsync != null)
            {
                await ctx.RefreshStorageQuotaAsync();
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to delete snapshots: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DownloadSelectedSnapshotZipAsync()
    {
        var ctx = _getContext();
        var snap = SelectedSnapshot;
        if (ctx?.Api == null || snap == null || !CanDeleteOrExportSelected) return;

        var defaultFileName = $"{SanitizeFileName(snap.FolderPath)}-{SanitizeFileName(snap.Name)}.zip";
        string? destinationPath;
        if (PickSaveZipPathAsync != null)
        {
            destinationPath = await PickSaveZipPathAsync(defaultFileName);
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                return; // User cancelled
            }
        }
        else
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            destinationPath = Path.Combine(downloads, defaultFileName);
        }

        IsBusy = true;
        try
        {
            await using var remoteStream = await ctx.Api.ExportSnapshotZipAsync(snap.Id);
            await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await remoteStream.CopyToAsync(fileStream);

            SetStatus($"Saved snapshot ZIP to {destinationPath}.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to download snapshot ZIP: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ConfirmDialogAcceptAsync()
    {
        var action = _pendingConfirmAction;
        IsConfirmVisible = false;
        _pendingConfirmAction = null;

        if (action != null)
        {
            await action();
        }
    }

    [RelayCommand]
    public void ConfirmDialogCancel()
    {
        IsConfirmVisible = false;
        _pendingConfirmAction = null;
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        IsStatusError = isError;
    }

    private void CancelInFlightRefresh()
    {
        try
        {
            _refreshCts?.Cancel();
            _refreshCts?.Dispose();
        }
        catch { }
        _refreshCts = null;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int unit = 0;
        while (val >= 1024 && unit < units.Length - 1)
        {
            val /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{val:0.##} {units[unit]}";
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
        var result = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(result) ? "snapshot" : result;
    }
}
