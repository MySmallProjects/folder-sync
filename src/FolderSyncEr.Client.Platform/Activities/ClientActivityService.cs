using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderSyncEr.Client.Platform;

public record ActivityRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Activity { get; init; } = string.Empty;
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public DateTime? TimestampEndUtc { get; init; }
    public int RepeatCount { get; init; } = 1;
    public string? Category { get; init; }
    public string? AccountId { get; init; }
    public string? AccountLabel { get; init; }
    public SyncRunDetails? SyncDetails { get; init; }
    public ConflictActivityDetails? ConflictDetails { get; init; }

    public DateTime EffectiveTimestampUtc => TimestampEndUtc ?? TimestampUtc;
}

public interface IClientActivityService : IDisposable
{
    event EventHandler<ActivityRecord>? ActivityAdded;
    event EventHandler<ActivityRecord>? ActivityUpdated;
    IReadOnlyList<ActivityRecord> GetActivities();
    void LogActivity(
        string activity,
        string? category = null,
        DateTime? timestampUtc = null,
        SyncRunDetails? syncDetails = null,
        ConflictActivityDetails? conflictDetails = null,
        string? accountId = null,
        string? accountLabel = null);
    Task SaveAsync();
}

/// <summary>
/// Wraps a shared <see cref="IClientActivityService"/> so all activities logged through it
/// are automatically tagged with a specific account's ID and display label.
/// </summary>
public sealed class ScopedClientActivityService : IClientActivityService
{
    private readonly IClientActivityService _inner;
    private readonly Func<string?> _getAccountId;
    private readonly Func<string?> _getAccountLabel;

    public ScopedClientActivityService(
        IClientActivityService inner,
        Func<string?> getAccountId,
        Func<string?> getAccountLabel)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _getAccountId = getAccountId ?? throw new ArgumentNullException(nameof(getAccountId));
        _getAccountLabel = getAccountLabel ?? throw new ArgumentNullException(nameof(getAccountLabel));
    }

    public event EventHandler<ActivityRecord>? ActivityAdded
    {
        add => _inner.ActivityAdded += value;
        remove => _inner.ActivityAdded -= value;
    }

    public event EventHandler<ActivityRecord>? ActivityUpdated
    {
        add => _inner.ActivityUpdated += value;
        remove => _inner.ActivityUpdated -= value;
    }

    public IReadOnlyList<ActivityRecord> GetActivities() => _inner.GetActivities();

    public void LogActivity(
        string activity,
        string? category = null,
        DateTime? timestampUtc = null,
        SyncRunDetails? syncDetails = null,
        ConflictActivityDetails? conflictDetails = null,
        string? accountId = null,
        string? accountLabel = null)
    {
        _inner.LogActivity(
            activity,
            category,
            timestampUtc,
            syncDetails,
            conflictDetails,
            accountId ?? _getAccountId(),
            accountLabel ?? _getAccountLabel());
    }

    public Task SaveAsync() => _inner.SaveAsync();

    public void Dispose()
    {
        // Do not dispose the shared inner service
    }
}

public class ClientActivityService : IClientActivityService
{
    private const int MaxActivityRetention = 1000;
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly List<ActivityRecord> _activities = new();
    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private DateTime _lastLoggedUtc = DateTime.MinValue;
    private string _lastLoggedActivity = string.Empty;
    private string? _lastLoggedAccountId;
    private Timer? _debounceSaveTimer;
    private bool _isDisposed;

    public event EventHandler<ActivityRecord>? ActivityAdded;
    public event EventHandler<ActivityRecord>? ActivityUpdated;

    public ClientActivityService(string? customFilePath = null)
    {
        _filePath = customFilePath ?? GetDefaultActivitiesFilePath();
        LoadFromDisk();
    }

    public static string GetDefaultActivitiesFilePath()
    {
        var configDir = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderSyncEr")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "foldersyncer");

        try
        {
            if (!Directory.Exists(configDir))
            {
                Directory.CreateDirectory(configDir);
            }
            return Path.Combine(configDir, "activities.json");
        }
        catch
        {
            var fallbackDir = Path.Combine(Path.GetTempPath(), "foldersyncer");
            if (!Directory.Exists(fallbackDir))
            {
                Directory.CreateDirectory(fallbackDir);
            }
            return Path.Combine(fallbackDir, "activities.json");
        }
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_filePath))
                    return;

                var json = File.ReadAllText(_filePath);
                var items = JsonSerializer.Deserialize<List<ActivityRecord>>(json, _jsonOptions);
                if (items != null)
                {
                    _activities.Clear();
                    _activities.AddRange(items.OrderByDescending(a => a.EffectiveTimestampUtc).Take(MaxActivityRetention));
                }
            }
            catch
            {
                // If the file is unreadable or corrupted, start fresh
            }
        }
    }

    public IReadOnlyList<ActivityRecord> GetActivities()
    {
        lock (_lock)
        {
            return _activities.ToList();
        }
    }

    public void LogActivity(
        string activity,
        string? category = null,
        DateTime? timestampUtc = null,
        SyncRunDetails? syncDetails = null,
        ConflictActivityDetails? conflictDetails = null,
        string? accountId = null,
        string? accountLabel = null)
    {
        if (string.IsNullOrWhiteSpace(activity))
            return;

        var now = timestampUtc ?? DateTime.UtcNow;

        lock (_lock)
        {
            // If the latest activity is a sync event with identical text for the same account, collapse by updating TimestampEndUtc and RepeatCount
            var isSyncEvent = string.Equals(category, "Sync", StringComparison.OrdinalIgnoreCase) || syncDetails != null;
            if (isSyncEvent && _activities.Count > 0)
            {
                var latest = _activities[0];
                var isLatestSync = string.Equals(latest.Category, "Sync", StringComparison.OrdinalIgnoreCase) || latest.SyncDetails != null;
                var sameAccount = string.Equals(latest.AccountId, accountId, StringComparison.OrdinalIgnoreCase);
                if (isLatestSync && sameAccount && string.Equals(latest.Activity, activity.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var updated = latest with
                    {
                        TimestampEndUtc = now,
                        RepeatCount = latest.RepeatCount + 1,
                        SyncDetails = syncDetails ?? latest.SyncDetails,
                        AccountLabel = accountLabel ?? latest.AccountLabel
                    };
                    _activities[0] = updated;
                    _lastLoggedActivity = activity;
                    _lastLoggedAccountId = accountId;
                    _lastLoggedUtc = now;
                    ActivityUpdated?.Invoke(this, updated);
                    ScheduleSave();
                    return;
                }
            }

            // Debounce duplicate non-sync events for the same account within 3 seconds
            if (syncDetails == null &&
                conflictDetails == null &&
                string.Equals(_lastLoggedActivity, activity, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_lastLoggedAccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                (now - _lastLoggedUtc).TotalSeconds < 3.0)
            {
                return;
            }

            _lastLoggedActivity = activity;
            _lastLoggedAccountId = accountId;
            _lastLoggedUtc = now;

            var record = new ActivityRecord
            {
                Activity = activity.Trim(),
                TimestampUtc = now,
                TimestampEndUtc = null,
                RepeatCount = 1,
                Category = category,
                AccountId = accountId,
                AccountLabel = accountLabel,
                SyncDetails = syncDetails,
                ConflictDetails = conflictDetails
            };

            _activities.Insert(0, record);
            if (_activities.Count > MaxActivityRetention)
            {
                _activities.RemoveRange(MaxActivityRetention, _activities.Count - MaxActivityRetention);
            }

            ActivityAdded?.Invoke(this, record);
            ScheduleSave();
        }
    }

    private void ScheduleSave()
    {
        lock (_lock)
        {
            if (_isDisposed) return;
            try
            {
                _debounceSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _debounceSaveTimer?.Dispose();
            }
            catch { }
            _debounceSaveTimer = new Timer(_ =>
            {
                if (_isDisposed) return;
                _ = SaveAsync();
            }, null, TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
        }
    }

    public async Task SaveAsync()
    {
        List<ActivityRecord> snapshot;
        lock (_lock)
        {
            snapshot = _activities.ToList();
        }

        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = _filePath + $".{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(snapshot, _jsonOptions);
            await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch
        {
            // Suppress save failures on disk edge cases
        }
    }

    public void SaveSync()
    {
        List<ActivityRecord> snapshot;
        lock (_lock)
        {
            snapshot = _activities.ToList();
        }

        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = _filePath + $".{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(snapshot, _jsonOptions);
            File.WriteAllText(tempPath, json);

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch
        {
            // Suppress save failures on disk edge cases
        }
    }

    /// <summary>
    /// Formats a timestamp into human-readable relative duration matching user specification:
    /// e.g. "just now", "5min", "8min", "1h", "1h 30m", "2h", "1d".
    /// </summary>
    public static string FormatRelativeTime(DateTime timestampUtc, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var diff = now - timestampUtc;
        if (diff < TimeSpan.Zero)
            diff = TimeSpan.Zero;

        if (diff.TotalMinutes < 1)
        {
            return "just now";
        }

        if (diff.TotalHours < 1)
        {
            var mins = (int)diff.TotalMinutes;
            return $"{mins}min";
        }

        if (diff.TotalDays < 1)
        {
            var hours = (int)diff.TotalHours;
            var remainingMins = diff.Minutes;
            return remainingMins > 0 ? $"{hours}h {remainingMins}m" : $"{hours}h";
        }

        var days = (int)diff.TotalDays;
        var remainingHours = diff.Hours;
        return remainingHours > 0 ? $"{days}d {remainingHours}h" : $"{days}d";
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try
        {
            _debounceSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _debounceSaveTimer?.Dispose();
        }
        catch { }
        _debounceSaveTimer = null;
        try
        {
            // Final synchronous save without async deadlock risk
            SaveSync();
        }
        catch
        {
        }
    }
}

