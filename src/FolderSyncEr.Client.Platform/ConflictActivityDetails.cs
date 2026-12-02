using System;

namespace FolderSyncEr.Client.Platform;

/// <summary>
/// Rich diagnostic and resolution details captured when a file sync conflict occurs,
/// persisted on ActivityRecord and displayed in the Activities "Details" dialog.
/// </summary>
public class ConflictActivityDetails
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Path { get; set; } = string.Empty;
    public string ConflictType { get; set; } = string.Empty;
    public string ConflictTypeDescription { get; set; } = string.Empty;
    public string PolicyUsed { get; set; } = string.Empty;
    public string ResolutionAction { get; set; } = string.Empty;
    public string? ConflictCopyPath { get; set; }
    public string HowToResolve { get; set; } = string.Empty;

    public long? LocalSize { get; set; }
    public DateTime? LocalModifiedUtc { get; set; }
    public string? LocalHash { get; set; }

    public long? RemoteSize { get; set; }
    public DateTime? RemoteModifiedUtc { get; set; }
    public string? RemoteHash { get; set; }

    public bool HasConflictCopy => !string.IsNullOrWhiteSpace(ConflictCopyPath);
    public string TimestampFormatted => TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
    public string LocalSizeFormatted => LocalSize.HasValue ? FormatBytes(LocalSize.Value) : "Not present locally";
    public string RemoteSizeFormatted => RemoteSize.HasValue ? FormatBytes(RemoteSize.Value) : "Not present on server";
    public string LocalModifiedFormatted => LocalModifiedUtc.HasValue && LocalModifiedUtc.Value > DateTime.MinValue
        ? LocalModifiedUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
        : "—";
    public string RemoteModifiedFormatted => RemoteModifiedUtc.HasValue && RemoteModifiedUtc.Value > DateTime.MinValue
        ? RemoteModifiedUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
        : "—";
    public string LocalHashShort => string.IsNullOrWhiteSpace(LocalHash)
        ? "—"
        : (LocalHash.Length > 12 ? LocalHash[..12] + "…" : LocalHash);
    public string RemoteHashShort => string.IsNullOrWhiteSpace(RemoteHash)
        ? "—"
        : (RemoteHash.Length > 12 ? RemoteHash[..12] + "…" : RemoteHash);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int idx = 0;
        while (size >= 1024 && idx < units.Length - 1)
        {
            size /= 1024;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{size:0.##} {units[idx]} ({bytes:N0} B)";
    }
}
