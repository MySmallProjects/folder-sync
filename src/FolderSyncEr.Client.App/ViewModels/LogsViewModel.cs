using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Contracts;

namespace FolderSyncEr.Client.App.ViewModels;

public sealed record ServerLogSource(
    string AccountId,
    string AccountLabel,
    IFileSyncApi Api,
    bool IsConnected,
    bool IsLoggedIn);

public sealed record ServerLogEntry(
    long Id,
    DateTime TimestampUtc,
    long? UserId,
    string? DeviceId,
    string Action,
    string? Path,
    string Result,
    string? Message,
    string? CorrelationId,
    string? AccountId = null,
    string? AccountLabel = null)
{
    public bool HasAccountLabel => !string.IsNullOrWhiteSpace(AccountLabel);

    public static ServerLogEntry FromDto(ActivityLogDto dto, string? accountId = null, string? accountLabel = null)
        => new(
            dto.Id,
            dto.TimestampUtc,
            dto.UserId,
            dto.DeviceId,
            dto.Action,
            dto.Path,
            dto.Result,
            dto.Message,
            dto.CorrelationId,
            accountId,
            accountLabel);
}

public partial class LogsViewModel : ViewModelBase, IDisposable
{
    private readonly Func<IReadOnlyList<ServerLogSource>> _getSources;
    private readonly Func<bool>? _canPoll;
    private Timer? _autoRefreshTimer;
    private bool _isDisposed;

    [ObservableProperty]
    private ObservableCollection<ServerLogEntry> _logs = new();

    public ObservableCollection<AccountFilterOption> AccountFilters { get; } = new();

    [ObservableProperty]
    private AccountFilterOption? _selectedAccountFilter;

    [ObservableProperty]
    private string _selectedActionFilter = "All";

    [ObservableProperty]
    private string _selectedResultFilter = "All";

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _autoRefreshEnabled = false;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public IReadOnlyList<string> ActionFilters { get; } = new[]
    {
        "All",
        "Upload",
        "Download",
        "Conflict",
        "Delete",
        "Restore",
        "Purge",
        "Move",
        "Login",
        "Error"
    };

    public IReadOnlyList<string> ResultFilters { get; } = new[]
    {
        "All",
        "Success",
        "Failure",
        "Conflict",
        "Rejected"
    };

    public LogsViewModel(IFileSyncApi api, Func<bool>? canPoll = null)
        : this(
            () => new[] { new ServerLogSource("default", api.ServerUrl, api, true, true) },
            canPoll)
    {
        ArgumentNullException.ThrowIfNull(api);
    }

    public LogsViewModel(Func<IReadOnlyList<ServerLogSource>> getSources, Func<bool>? canPoll = null)
    {
        _getSources = getSources ?? throw new ArgumentNullException(nameof(getSources));
        _canPoll = canPoll;

        SyncAccountFilters(Array.Empty<(string, string)>());

        // Start auto-refresh timer (every 4 seconds)
        _autoRefreshTimer = new Timer(async _ =>
        {
            if (_isDisposed) return;
            try
            {
                if (AutoRefreshEnabled && !IsLoading && (_canPoll == null || _canPoll()))
                {
                    await LoadLogsAsync(silent: true);
                }
            }
            catch
            {
                // Suppress background timer errors to prevent crashing
            }
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
    }

    public void SyncAccountFilters(IEnumerable<(string Id, string Label)> accounts)
    {
        var previousId = SelectedAccountFilter?.AccountId;
        var list = new List<AccountFilterOption> { new(null, "All Servers") };
        foreach (var (id, label) in accounts)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                list.Add(new AccountFilterOption(id, string.IsNullOrWhiteSpace(label) ? id : label));
            }
        }

        AccountFilters.Clear();
        foreach (var opt in list)
        {
            AccountFilters.Add(opt);
        }

        SelectedAccountFilter = previousId != null
            ? AccountFilters.FirstOrDefault(o => string.Equals(o.AccountId, previousId, StringComparison.OrdinalIgnoreCase)) ?? AccountFilters[0]
            : AccountFilters[0];
    }

    partial void OnSelectedAccountFilterChanged(AccountFilterOption? value) => _ = LoadLogsAsync();
    partial void OnSelectedActionFilterChanged(string value) => _ = LoadLogsAsync();
    partial void OnSelectedResultFilterChanged(string value) => _ = LoadLogsAsync();
    partial void OnSearchQueryChanged(string value) => _ = LoadLogsAsync();

    [RelayCommand]
    public async Task RefreshAsync() => await LoadLogsAsync();

    [RelayCommand]
    public void ClearDisplay()
    {
        Logs.Clear();
        StatusMessage = "Log display cleared.";
    }

    private async Task LoadLogsAsync(bool silent = false)
    {
        if (_isDisposed) return;
        if (!silent) IsLoading = true;

        try
        {
            var action = SelectedActionFilter == "All" ? null : SelectedActionFilter;
            var result = SelectedResultFilter == "All" ? null : SelectedResultFilter;
            var path = string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery.Trim();

            var sources = _getSources()
                .Where(s => s.IsConnected && s.IsLoggedIn)
                .ToList();

            var filterAccountId = SelectedAccountFilter?.AccountId;
            if (!string.IsNullOrWhiteSpace(filterAccountId))
            {
                sources = sources
                    .Where(s => string.Equals(s.AccountId, filterAccountId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (sources.Count == 0)
            {
                void UpdateEmpty()
                {
                    Logs = new ObservableCollection<ServerLogEntry>();
                    StatusMessage = "No connected & signed-in server available for logs.";
                }
                RunOnUi(UpdateEmpty);
                return;
            }

            var tasks = sources.Select(async source =>
            {
                try
                {
                    var paged = await source.Api.GetLogsAsync(
                        page: 1,
                        pageSize: 100,
                        action: action,
                        result: result,
                        path: path);
                    var entries = paged.Items
                        .Select(dto => ServerLogEntry.FromDto(dto, source.AccountId, source.AccountLabel))
                        .ToList();
                    return (Entries: entries, Total: paged.TotalCount, Error: (string?)null);
                }
                catch (Exception ex)
                {
                    return (Entries: new List<ServerLogEntry>(), Total: 0, Error: ex.Message);
                }
            });

            var results = await Task.WhenAll(tasks);
            var combined = results
                .SelectMany(r => r.Entries)
                .OrderByDescending(e => e.TimestampUtc)
                .Take(100)
                .ToList();
            var totalCount = results.Sum(r => r.Total);
            var errors = results.Where(r => !string.IsNullOrWhiteSpace(r.Error)).Select(r => r.Error!).ToList();

            RunOnUi(() =>
            {
                Logs = new ObservableCollection<ServerLogEntry>(combined);
                StatusMessage = errors.Count > 0 && combined.Count == 0
                    ? $"Failed to fetch logs: {errors[0]}"
                    : $"Loaded {Logs.Count} log entries (Total: {totalCount})";
            });
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                RunOnUi(() => StatusMessage = $"Failed to fetch logs: {ex.Message}");
            }
        }
        finally
        {
            if (!silent) RunOnUi(() => IsLoading = false);
        }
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

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try
        {
            _autoRefreshTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _autoRefreshTimer?.Dispose();
        }
        catch { }
        _autoRefreshTimer = null;
    }
}
