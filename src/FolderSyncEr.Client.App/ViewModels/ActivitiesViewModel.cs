using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FolderSyncEr.Client.Platform;

namespace FolderSyncEr.Client.App.ViewModels;

public class ActivitySegment
{
    public string Text { get; }
    public IBrush Brush { get; }
    public FontWeight Weight { get; }

    public ActivitySegment(string text, IBrush brush, FontWeight weight = FontWeight.Normal)
    {
        Text = text;
        Brush = brush;
        Weight = weight;
    }
}

public sealed record AccountFilterOption(string? AccountId, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public partial class ActivityItemViewModel : ViewModelBase
{
    public string Id { get; }
    public string Activity { get; }
    public DateTime TimestampUtc { get; }
    public string? Category { get; }
    public string? AccountId { get; }
    public string? AccountLabel { get; private set; }
    public bool HasAccountLabel => !string.IsNullOrWhiteSpace(AccountLabel);
    public IReadOnlyList<ActivitySegment> Segments { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveTimestampUtc))]
    [NotifyPropertyChangedFor(nameof(FullTimestampText))]
    [NotifyPropertyChangedFor(nameof(HasRepeatCount))]
    [NotifyPropertyChangedFor(nameof(RepeatCountText))]
    [NotifyPropertyChangedFor(nameof(RepeatCountTooltip))]
    private DateTime? _timestampEndUtc;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRepeatCount))]
    [NotifyPropertyChangedFor(nameof(RepeatCountText))]
    [NotifyPropertyChangedFor(nameof(RepeatCountTooltip))]
    [NotifyPropertyChangedFor(nameof(FullTimestampText))]
    private int _repeatCount = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncDetails))]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    private SyncRunDetails? _syncDetails;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflictDetails))]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    private ConflictActivityDetails? _conflictDetails;

    public bool HasSyncDetails => SyncDetails != null;
    public bool HasConflictDetails => ConflictDetails != null;
    public bool HasDetails => HasSyncDetails || HasConflictDetails;

    public DateTime EffectiveTimestampUtc => TimestampEndUtc ?? TimestampUtc;

    public bool HasRepeatCount => RepeatCount > 1;

    public string RepeatCountText => $"x{RepeatCount}";

    public string RepeatCountTooltip => HasRepeatCount
        ? $"Occurred {RepeatCount} times between {TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC and {EffectiveTimestampUtc:yyyy-MM-dd HH:mm:ss} UTC"
        : TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

    public string FullTimestampText => HasRepeatCount
        ? $"Started:  {TimestampUtc:yyyy-MM-dd HH:mm:ss 'UTC'}\nLast Run: {EffectiveTimestampUtc:yyyy-MM-dd HH:mm:ss 'UTC'} ({RepeatCount} runs)"
        : TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

    private readonly Action<SyncRunDetails>? _openDetailsAction;
    private readonly Action<ConflictActivityDetails>? _openConflictDetailsAction;

    [ObservableProperty]
    private string _whenText = string.Empty;

    public static readonly IBrush DefaultBrush = Brush.Parse("#D1D5DB"); // Silver / neutral
    public static readonly IBrush FileBrush = Brush.Parse("#60A5FA");    // Bright blue (file/folder)
    public static readonly IBrush UserBrush = Brush.Parse("#C084FC");    // Soft purple (user)
    public static readonly IBrush SuccessBrush = Brush.Parse("#34D399"); // Emerald green (success/restored/re-established)
    public static readonly IBrush FailureBrush = Brush.Parse("#F87171"); // Soft red (fail/lost/offline/deleted)
    public static readonly IBrush WarningBrush = Brush.Parse("#FBBF24"); // Amber (conflict/warning/paused)
    public static readonly IBrush MutedBrush = Brush.Parse("#9CA3AF");   // Muted gray

    public ActivityItemViewModel(
        ActivityRecord record,
        DateTime? nowUtc = null,
        Action<SyncRunDetails>? openDetailsAction = null,
        Action<ConflictActivityDetails>? openConflictDetailsAction = null)
    {
        Id = record.Id;
        Activity = record.Activity;
        TimestampUtc = record.TimestampUtc;
        TimestampEndUtc = record.TimestampEndUtc;
        RepeatCount = record.RepeatCount;
        Category = record.Category;
        AccountId = record.AccountId;
        AccountLabel = record.AccountLabel;
        SyncDetails = record.SyncDetails;
        ConflictDetails = record.ConflictDetails;
        _openDetailsAction = openDetailsAction;
        _openConflictDetailsAction = openConflictDetailsAction;
        Segments = ParseSegments(Activity);
        RefreshWhen(nowUtc);
    }

    public void UpdateFrom(ActivityRecord record, DateTime? nowUtc = null)
    {
        TimestampEndUtc = record.TimestampEndUtc;
        RepeatCount = record.RepeatCount;
        SyncDetails = record.SyncDetails;
        ConflictDetails = record.ConflictDetails;
        if (!string.IsNullOrWhiteSpace(record.AccountLabel) && !string.Equals(AccountLabel, record.AccountLabel, StringComparison.Ordinal))
        {
            AccountLabel = record.AccountLabel;
            OnPropertyChanged(nameof(AccountLabel));
            OnPropertyChanged(nameof(HasAccountLabel));
        }
        RefreshWhen(nowUtc);
    }

    [RelayCommand]
    public void OpenDetails()
    {
        if (SyncDetails != null)
        {
            SyncDetails.TimestampStartUtc = HasRepeatCount ? TimestampUtc : null;
            SyncDetails.RepeatCount = RepeatCount;
            _openDetailsAction?.Invoke(SyncDetails);
        }
        else if (ConflictDetails != null)
        {
            _openConflictDetailsAction?.Invoke(ConflictDetails);
        }
    }

    public void RefreshWhen(DateTime? nowUtc = null)
    {
        WhenText = ClientActivityService.FormatRelativeTime(EffectiveTimestampUtc, nowUtc);
    }

    public static IReadOnlyList<ActivitySegment> ParseSegments(string activity)
    {
        var list = new List<ActivitySegment>();
        if (string.IsNullOrWhiteSpace(activity))
            return list;

        var text = activity.Trim();

        // 1. "Sync successful" or "Sync successful (N items)"
        if (text.StartsWith("Sync successful", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Sync ", DefaultBrush));
            list.Add(new ActivitySegment("successful", SuccessBrush, FontWeight.SemiBold));
            var remainder = text.Substring("Sync successful".Length);
            if (!string.IsNullOrEmpty(remainder))
            {
                list.Add(new ActivitySegment(remainder, FileBrush, FontWeight.SemiBold));
            }
            return list;
        }

        // 2. "Sync failed" or "Sync failed: <message>"
        if (text.StartsWith("Sync failed", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Sync ", DefaultBrush));
            list.Add(new ActivitySegment("failed", FailureBrush, FontWeight.SemiBold));
            var remainder = text.Substring("Sync failed".Length);
            if (!string.IsNullOrEmpty(remainder))
            {
                list.Add(new ActivitySegment(remainder, FailureBrush));
            }
            return list;
        }

        // 3. "Connection lost"
        if (text.Equals("Connection lost", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Connection ", DefaultBrush));
            list.Add(new ActivitySegment("lost", FailureBrush, FontWeight.SemiBold));
            return list;
        }

        // 4. "Connection re-established"
        if (text.Equals("Connection re-established", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Connection ", DefaultBrush));
            list.Add(new ActivitySegment("re-established", SuccessBrush, FontWeight.SemiBold));
            return list;
        }

        // 4b. "Server unreachable"
        if (text.Equals("Server unreachable", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Server ", DefaultBrush));
            list.Add(new ActivitySegment("unreachable", FailureBrush, FontWeight.SemiBold));
            return list;
        }

        // 4c. "Server online"
        if (text.Equals("Server online", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Server ", DefaultBrush));
            list.Add(new ActivitySegment("online", SuccessBrush, FontWeight.SemiBold));
            return list;
        }

        // 5. "Network offline"
        if (text.Equals("Network offline", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Network ", DefaultBrush));
            list.Add(new ActivitySegment("offline", FailureBrush, FontWeight.SemiBold));
            return list;
        }

        // 6. "Network restored"
        if (text.Equals("Network restored", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Network ", DefaultBrush));
            list.Add(new ActivitySegment("restored", SuccessBrush, FontWeight.SemiBold));
            return list;
        }

        // 7. "Logged in as <User>"
        if (text.StartsWith("Logged in as ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Logged in as ", DefaultBrush));
            var user = text.Substring("Logged in as ".Length);
            list.Add(new ActivitySegment(user, UserBrush, FontWeight.SemiBold));
            return list;
        }

        // 8. "Logged out"
        if (text.Equals("Logged out", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Logged ", DefaultBrush));
            list.Add(new ActivitySegment("out", MutedBrush, FontWeight.SemiBold));
            return list;
        }

        // 9. "Sync paused" / "Sync resumed"
        if (text.Equals("Sync paused", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Sync ", DefaultBrush));
            list.Add(new ActivitySegment("paused", WarningBrush, FontWeight.SemiBold));
            return list;
        }
        if (text.Equals("Sync resumed", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Sync ", DefaultBrush));
            list.Add(new ActivitySegment("resumed", SuccessBrush, FontWeight.SemiBold));
            return list;
        }

        // 10. "You created <file>"
        if (text.StartsWith("You created ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("You created ", DefaultBrush));
            list.Add(new ActivitySegment(text.Substring("You created ".Length), FileBrush, FontWeight.SemiBold));
            return list;
        }

        // 11. "You modified <file>"
        if (text.StartsWith("You modified ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("You modified ", DefaultBrush));
            list.Add(new ActivitySegment(text.Substring("You modified ".Length), FileBrush, FontWeight.SemiBold));
            return list;
        }

        // 12. "You deleted <file> forever" vs "You deleted <file>"
        if (text.StartsWith("You deleted ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("You deleted ", DefaultBrush));
            var rest = text.Substring("You deleted ".Length);
            if (rest.EndsWith(" forever", StringComparison.OrdinalIgnoreCase))
            {
                var file = rest.Substring(0, rest.Length - " forever".Length);
                list.Add(new ActivitySegment(file, FileBrush, FontWeight.SemiBold));
                list.Add(new ActivitySegment(" forever", FailureBrush, FontWeight.SemiBold));
            }
            else
            {
                list.Add(new ActivitySegment(rest, FileBrush, FontWeight.SemiBold));
            }
            return list;
        }

        // 13. "You renamed <old> to <new>"
        if (text.StartsWith("You renamed ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("You renamed ", DefaultBrush));
            var rest = text.Substring("You renamed ".Length);
            var toIdx = rest.IndexOf(" to ", StringComparison.OrdinalIgnoreCase);
            if (toIdx > 0)
            {
                var oldName = rest.Substring(0, toIdx);
                var newName = rest.Substring(toIdx + 4);
                list.Add(new ActivitySegment(oldName, FileBrush, FontWeight.SemiBold));
                list.Add(new ActivitySegment(" to ", DefaultBrush));
                list.Add(new ActivitySegment(newName, FileBrush, FontWeight.SemiBold));
            }
            else
            {
                list.Add(new ActivitySegment(rest, FileBrush, FontWeight.SemiBold));
            }
            return list;
        }

        // 14. "Restored <file>"
        if (text.StartsWith("Restored ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Restored ", SuccessBrush, FontWeight.SemiBold));
            list.Add(new ActivitySegment(text.Substring("Restored ".Length), FileBrush, FontWeight.SemiBold));
            return list;
        }

        // 15. "Trash emptied"
        if (text.Equals("Trash emptied", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Trash ", DefaultBrush));
            list.Add(new ActivitySegment("emptied", SuccessBrush, FontWeight.SemiBold));
            return list;
        }

        // 16a. "Conflict on <file> — <resolution>"
        if (text.StartsWith("Conflict on ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Conflict on ", WarningBrush, FontWeight.SemiBold));
            var rest = text.Substring("Conflict on ".Length);
            var dashIdx = rest.IndexOf(" — ", StringComparison.Ordinal);
            if (dashIdx > 0)
            {
                list.Add(new ActivitySegment(rest.Substring(0, dashIdx), FileBrush, FontWeight.SemiBold));
                list.Add(new ActivitySegment(rest.Substring(dashIdx), MutedBrush));
            }
            else
            {
                list.Add(new ActivitySegment(rest, FileBrush, FontWeight.SemiBold));
            }
            return list;
        }

        // 16b. Legacy: "Conflict detected on <file>"
        if (text.StartsWith("Conflict detected on ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Conflict detected on ", WarningBrush, FontWeight.SemiBold));
            list.Add(new ActivitySegment(text.Substring("Conflict detected on ".Length), FileBrush, FontWeight.SemiBold));
            return list;
        }

        // 17. Legacy fallback: "Synced <item>"
        if (text.StartsWith("Synced ", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ActivitySegment("Synced ", DefaultBrush));
            list.Add(new ActivitySegment(text.Substring("Synced ".Length), FileBrush, FontWeight.SemiBold));
            return list;
        }

        // General fallback
        list.Add(new ActivitySegment(text, DefaultBrush));
        return list;
    }
}

public partial class ActivitiesViewModel : ViewModelBase
{
    private readonly IClientActivityService _activityService;

    public ObservableCollection<ActivityItemViewModel> Activities { get; } = new();
    public ObservableCollection<ActivityItemViewModel> FilteredActivities { get; } = new();
    public ObservableCollection<AccountFilterOption> AccountFilters { get; } = new();

    [ObservableProperty]
    private AccountFilterOption? _selectedAccountFilter;

    partial void OnSelectedAccountFilterChanged(AccountFilterOption? value) => ApplyFilter();

    [ObservableProperty]
    private string _searchText = string.Empty;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    [ObservableProperty]
    private string _summaryText = string.Empty;

    public bool HasActivities => FilteredActivities.Count > 0;
    public bool IsEmpty => FilteredActivities.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncDetailsStatusBrush))]
    private SyncRunDetails? _selectedSyncDetails;

    [ObservableProperty]
    private bool _isSyncDetailsVisible;

    public IBrush SyncDetailsStatusBrush => SelectedSyncDetails?.Success == true
        ? ActivityItemViewModel.SuccessBrush
        : ActivityItemViewModel.FailureBrush;

    [ObservableProperty]
    private ConflictActivityDetails? _selectedConflictDetails;

    [ObservableProperty]
    private bool _isConflictDetailsVisible;

    [RelayCommand]
    public void OpenSyncDetails(SyncRunDetails? details)
    {
        if (details == null) return;
        IsConflictDetailsVisible = false;
        SelectedConflictDetails = null;
        SelectedSyncDetails = details;
        IsSyncDetailsVisible = true;
    }

    [RelayCommand]
    public void CloseSyncDetails()
    {
        IsSyncDetailsVisible = false;
        SelectedSyncDetails = null;
    }

    [RelayCommand]
    public void OpenConflictDetails(ConflictActivityDetails? details)
    {
        if (details == null) return;
        IsSyncDetailsVisible = false;
        SelectedSyncDetails = null;
        SelectedConflictDetails = details;
        IsConflictDetailsVisible = true;
    }

    [RelayCommand]
    public void CloseConflictDetails()
    {
        IsConflictDetailsVisible = false;
        SelectedConflictDetails = null;
    }

    public ActivitiesViewModel(IClientActivityService activityService)
    {
        _activityService = activityService ?? throw new ArgumentNullException(nameof(activityService));

        // Load existing activities
        var existing = _activityService.GetActivities();
        var now = DateTime.UtcNow;
        foreach (var record in existing)
        {
            Activities.Add(new ActivityItemViewModel(record, now, OpenSyncDetails, OpenConflictDetails));
        }

        SyncAccountFilters(Array.Empty<(string, string)>());
        ApplyFilter();

        _activityService.ActivityAdded += OnActivityAdded;
        _activityService.ActivityUpdated += OnActivityUpdated;
    }

    public void SyncAccountFilters(IEnumerable<(string Id, string Label)> accounts)
    {
        var previousSelectedId = SelectedAccountFilter?.AccountId;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new List<AccountFilterOption>
        {
            new(null, "All Accounts")
        };

        foreach (var (id, label) in accounts)
        {
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
            {
                options.Add(new AccountFilterOption(id, string.IsNullOrWhiteSpace(label) ? id : label));
            }
        }

        // Also include any historical accounts present in loaded activities
        foreach (var act in Activities)
        {
            if (!string.IsNullOrWhiteSpace(act.AccountId) && seen.Add(act.AccountId))
            {
                options.Add(new AccountFilterOption(
                    act.AccountId,
                    !string.IsNullOrWhiteSpace(act.AccountLabel) ? act.AccountLabel! : act.AccountId));
            }
        }

        AccountFilters.Clear();
        foreach (var opt in options)
        {
            AccountFilters.Add(opt);
        }

        SelectedAccountFilter = previousSelectedId != null
            ? AccountFilters.FirstOrDefault(o => string.Equals(o.AccountId, previousSelectedId, StringComparison.OrdinalIgnoreCase)) ?? AccountFilters[0]
            : AccountFilters[0];
    }

    private void OnActivityAdded(object? sender, ActivityRecord record)
    {
        void AddToUi()
        {
            var item = new ActivityItemViewModel(record, openDetailsAction: OpenSyncDetails, openConflictDetailsAction: OpenConflictDetails);
            Activities.Insert(0, item);
            if (!string.IsNullOrWhiteSpace(record.AccountId) &&
                !AccountFilters.Any(f => string.Equals(f.AccountId, record.AccountId, StringComparison.OrdinalIgnoreCase)))
            {
                AccountFilters.Add(new AccountFilterOption(
                    record.AccountId,
                    !string.IsNullOrWhiteSpace(record.AccountLabel) ? record.AccountLabel! : record.AccountId));
            }
            ApplyFilter();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            AddToUi();
        }
        else
        {
            Dispatcher.UIThread.Post(AddToUi);
        }
    }

    private void OnActivityUpdated(object? sender, ActivityRecord record)
    {
        void UpdateInUi()
        {
            var match = Activities.FirstOrDefault(a => a.Id == record.Id);
            if (match != null)
            {
                match.UpdateFrom(record);
            }
            else
            {
                var item = new ActivityItemViewModel(record, openDetailsAction: OpenSyncDetails, openConflictDetailsAction: OpenConflictDetails);
                Activities.Insert(0, item);
                ApplyFilter();
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            UpdateInUi();
        }
        else
        {
            Dispatcher.UIThread.Post(UpdateInUi);
        }
    }

    public void UpdateWhenTimes()
    {
        var now = DateTime.UtcNow;
        foreach (var item in Activities)
        {
            item.RefreshWhen(now);
        }
    }

    private void ApplyFilter()
    {
        FilteredActivities.Clear();
        var query = SearchText?.Trim();
        var accountIdFilter = SelectedAccountFilter?.AccountId;

        IEnumerable<ActivityItemViewModel> matches = Activities;
        if (!string.IsNullOrWhiteSpace(accountIdFilter))
        {
            matches = matches.Where(a => string.Equals(a.AccountId, accountIdFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(query))
        {
            matches = matches.Where(a =>
                a.Activity.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(a.AccountLabel) && a.AccountLabel.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var match in matches)
        {
            FilteredActivities.Add(match);
        }

        OnPropertyChanged(nameof(HasActivities));
        OnPropertyChanged(nameof(IsEmpty));

        SummaryText = FilteredActivities.Count == 1
            ? "1 activity"
            : $"{FilteredActivities.Count} activities";
    }
}
