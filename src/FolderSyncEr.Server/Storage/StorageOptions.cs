namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Configuration bound to the <c>Storage</c> section in <c>appsettings.json</c>.
/// </summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Storage backend provider name. Supported: "Local" (default).
    /// Future providers (e.g. "S3", "Sftp", "Smb") can be plugged in via <see cref="StorageServiceCollectionExtensions.AddBlobStorage"/>.
    /// </summary>
    public string Provider { get; set; } = "Local";

    /// <summary>
    /// Root directory used by the Local storage provider (or local scratch staging for remote providers).
    /// </summary>
    public string RootPath { get; set; } = "storage";

    /// <summary>
    /// Maximum allowed file upload size in bytes (default: 4 GiB).
    /// </summary>
    public long MaxUploadBytes { get; set; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Number of previous versions retained per file (default: 5).
    /// </summary>
    public int VersionRetentionCount { get; set; } = 5;

    /// <summary>
    /// Optional per-user storage quota in bytes.
    /// </summary>
    public long? UserQuotaBytes { get; set; }
}
