using System;
using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FolderSyncEr.Client.App.ViewModels;

public partial class ExplorerItemViewModel : ViewModelBase
{
    private static readonly IBrush ActiveNameBrush = Brush.Parse("#F9FAFB");
    private static readonly IBrush DeletedNameBrush = Brush.Parse("#9CA3AF");
    private static readonly IBrush FallbackStatusBrush = Brush.Parse("#9CA3AF");

    private readonly Action<ExplorerItemViewModel>? _onExpand;
    private bool _childrenMaterialized;

    public bool IsPlaceholder { get; private init; }

    public string Name { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public string? ServerFileId { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsDeleted { get; init; }
    public bool IsServerDeleted { get; init; }
    public bool IsPendingDelete { get; init; }
    public bool CanRestoreOrPurge => IsServerDeleted && !string.IsNullOrWhiteSpace(ServerFileId);

    public string SyncStatus { get; init; } = string.Empty;
    public IBrush StatusBrush { get; init; } = FallbackStatusBrush;
    public string StatusToolTip { get; init; } = string.Empty;

    public long? ServerVersion { get; init; }
    public string VersionText => ServerVersion.HasValue ? $"v{ServerVersion.Value}" : string.Empty;
    public bool HasVersionBadge => !IsDirectory && ServerVersion.HasValue;
    public bool HasSyncStatusBadge => !string.IsNullOrEmpty(SyncStatus);

    public IBrush NameBrush => IsDeleted ? DeletedNameBrush : ActiveNameBrush;
    public TextDecorationCollection? NameTextDecorations => IsDeleted ? TextDecorations.Strikethrough : null;

    // Inspector metadata
    public bool LocalExists { get; init; }
    public long? LocalSize { get; init; }
    public DateTime? LocalModifiedUtc { get; init; }

    public bool ServerExists { get; init; }
    public long? ServerSize { get; init; }
    public DateTime? ServerModifiedUtc { get; init; }
    public string? ServerSha256 { get; init; }
    public DateTime? UploadedAtUtc { get; init; }
    public string? UploadedByDeviceId { get; init; }
    public string? ErrorMessage { get; init; }

    public int FolderFileCount { get; init; }
    public int FolderSubfolderCount { get; init; }
    public long FolderTotalSize { get; init; }
    public string FolderStatusBreakdown { get; init; } = string.Empty;

    public string TypeLabel => IsDirectory
        ? (IsDeleted ? "Folder (Deleted)" : "Folder")
        : (IsServerDeleted ? "File (Server Trash)" : IsPendingDelete ? "File (Pending Delete)" : "File");

    public string LocalSizeFormatted => LocalExists && LocalSize.HasValue ? FormatBytes(LocalSize.Value) : "—";
    public string LocalModifiedText => LocalExists && LocalModifiedUtc.HasValue
        ? LocalModifiedUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
        : "—";

    public string ServerSizeFormatted => ServerExists && ServerSize.HasValue ? FormatBytes(ServerSize.Value) : "—";
    public string ServerModifiedText => ServerExists && ServerModifiedUtc.HasValue
        ? ServerModifiedUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
        : "—";

    public string UploadedAtText => UploadedAtUtc.HasValue
        ? UploadedAtUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
        : "—";

    public string ServerVersionText => ServerVersion.HasValue ? $"v{ServerVersion.Value}" : "—";
    public string ServerSha256Text => !string.IsNullOrWhiteSpace(ServerSha256) ? ServerSha256 : "—";
    public string UploadedByDeviceText => !string.IsNullOrWhiteSpace(UploadedByDeviceId) ? UploadedByDeviceId : "—";

    [ObservableProperty]
    private string _serverHistorySizeText = "—";
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasFolderStatusBreakdown => IsDirectory && !string.IsNullOrWhiteSpace(FolderStatusBreakdown);
    public string FolderContentsSummary => $"{FolderFileCount} {(FolderFileCount == 1 ? "file" : "files")}, {FolderSubfolderCount} {(FolderSubfolderCount == 1 ? "folder" : "folders")} ({FormatBytes(FolderTotalSize)})";

    public ObservableCollection<ExplorerItemViewModel> Children { get; } = new();

    [ObservableProperty]
    private bool _isExpanded;

    public string Icon => IsDirectory
        ? (IsExpanded ? "📂" : "📁")
        : GetFileIcon(Name);

    public ExplorerItemViewModel(Action<ExplorerItemViewModel>? onExpand = null, bool hasLazyChildren = false)
    {
        _onExpand = onExpand;
        if (hasLazyChildren)
        {
            Children.Add(CreatePlaceholder());
        }
        else
        {
            _childrenMaterialized = true;
        }
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(Icon));
        if (value && !_childrenMaterialized)
        {
            EnsureChildrenMaterialized();
        }
    }

    public void EnsureChildrenMaterialized()
    {
        if (_childrenMaterialized)
        {
            return;
        }

        _childrenMaterialized = true;
        _onExpand?.Invoke(this);
    }

    public static ExplorerItemViewModel CreatePlaceholder() => new()
    {
        IsPlaceholder = true,
        Name = "Loading..."
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double val = bytes;
        while (val >= 1024 && i < units.Length - 1)
        {
            val /= 1024;
            i++;
        }
        return $"{val:0.#} {units[i]}";
    }

    private static string GetFileIcon(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" => "🖼️",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "🎬",
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => "🎵",
            ".zip" or ".tar" or ".gz" or ".7z" or ".rar" => "📦",
            ".pdf" => "📕",
            ".md" or ".txt" or ".log" or ".rtf" => "📝",
            ".json" or ".xml" or ".yaml" or ".yml" or ".toml" or ".ini" or ".config" => "⚙️",
            ".cs" or ".js" or ".ts" or ".py" or ".java" or ".cpp" or ".c" or ".h" or ".html" or ".css" or ".axaml" or ".xaml" => "💻",
            ".db" or ".sqlite" or ".sql" => "🗄️",
            _ => "📄"
        };
    }
}
