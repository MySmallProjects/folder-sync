namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Configuration bound to the <c>Storage</c> section in <c>appsettings.json</c>.
/// </summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Storage backend provider name. Supported: "Local" (default), "S3", "Smb", "Sftp", "Ftp".
    /// </summary>
    public string Provider { get; set; } = "Local";

    /// <summary>
    /// Root directory used by the Local storage provider.
    /// </summary>
    public string RootPath { get; set; } = "storage";

    /// <summary>
    /// Optional local scratch directory used to stage in-flight uploads (hashing &amp; conflict checks)
    /// before committing to remote backends (S3, SMB). Defaults to the OS temp directory when omitted.
    /// </summary>
    public string? TempPath { get; set; }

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

    /// <summary>
    /// Configuration for the "S3" storage provider (AWS S3, MinIO, Cloudflare R2, Backblaze B2, etc.).
    /// </summary>
    public S3StorageOptions S3 { get; set; } = new();

    /// <summary>
    /// Configuration for the "Smb" storage provider (SMB2/CIFS shares via SMBLibrary).
    /// </summary>
    public SmbStorageOptions Smb { get; set; } = new();

    /// <summary>
    /// Configuration for the "Sftp" storage provider (SSH/SFTP via SSH.NET).
    /// </summary>
    public SftpStorageOptions Sftp { get; set; } = new();

    /// <summary>
    /// Configuration for the "Ftp" storage provider (FTP/FTPS via FluentFTP).
    /// </summary>
    public FtpStorageOptions Ftp { get; set; } = new();
}

public sealed class S3StorageOptions
{
    /// <summary>Target S3 bucket name.</summary>
    public string BucketName { get; set; } = string.Empty;

    /// <summary>AWS region (e.g. "us-east-1"). Used for request signing even with custom endpoints.</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>Optional custom endpoint URL for S3-compatible services (MinIO, R2, B2, Garage, Ceph).</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>Use path-style addressing (recommended for MinIO / self-hosted S3-compatible stores).</summary>
    public bool ForcePathStyle { get; set; } = true;

    /// <summary>Optional key prefix inside the bucket (e.g. "foldersyncer").</summary>
    public string? KeyPrefix { get; set; }

    /// <summary>Static access key ID. Leave empty to use the default AWS credential chain.</summary>
    public string? AccessKey { get; set; }

    /// <summary>Static secret access key. Leave empty to use the default AWS credential chain.</summary>
    public string? SecretKey { get; set; }
}

public sealed class SmbStorageOptions
{
    /// <summary>SMB server hostname or IP address (e.g. "192.168.1.50" or "nas.local").</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>SMB2 Direct TCP port (default: 445).</summary>
    public int Port { get; set; } = 445;

    /// <summary>Share name on the SMB server (e.g. "foldersyncer").</summary>
    public string ShareName { get; set; } = string.Empty;

    /// <summary>Optional base directory inside the share (e.g. "FolderSyncEr/blobs").</summary>
    public string? BasePath { get; set; }

    /// <summary>Optional domain/workgroup name (leave empty for standard Samba/local accounts).</summary>
    public string? Domain { get; set; }

    /// <summary>Username for SMB authentication (leave empty for guest/anonymous).</summary>
    public string? Username { get; set; }

    /// <summary>Password for SMB authentication.</summary>
    public string? Password { get; set; }
}

public sealed class SftpStorageOptions
{
    /// <summary>SFTP server hostname or IP address.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>SSH/SFTP port (default: 22).</summary>
    public int Port { get; set; } = 22;

    /// <summary>Optional base directory on the SFTP server (e.g. "/srv/foldersyncer/blobs" or "blobs").</summary>
    public string? BasePath { get; set; }

    /// <summary>SSH username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Optional password for password authentication.</summary>
    public string? Password { get; set; }

    /// <summary>Optional path to an SSH private key file (OpenSSH, RSA, ED25519, ECDSA).</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>Optional passphrase for an encrypted SSH private key.</summary>
    public string? PrivateKeyPassphrase { get; set; }

    /// <summary>
    /// Optional expected server host key fingerprint (SHA-256 base64 like "SHA256:..." or hex MD5/SHA-256).
    /// When set, the server's host key is strictly verified on every connection.
    /// </summary>
    public string? HostKeyFingerprint { get; set; }
}

public sealed class FtpStorageOptions
{
    /// <summary>FTP/FTPS server hostname or IP address.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>FTP port (default: 21; typically 990 for Implicit FTPS).</summary>
    public int Port { get; set; } = 21;

    /// <summary>Optional base directory on the FTP server (e.g. "/foldersyncer/blobs").</summary>
    public string? BasePath { get; set; }

    /// <summary>FTP username (defaults to "anonymous" if empty).</summary>
    public string? Username { get; set; }

    /// <summary>FTP password.</summary>
    public string? Password { get; set; }

    /// <summary>TLS encryption mode: "Auto" (default), "Explicit", "Implicit", or "None".</summary>
    public string EncryptionMode { get; set; } = "Auto";

    /// <summary>Allow self-signed / untrusted TLS certificates for FTPS on private LANs (default: false).</summary>
    public bool AllowInvalidCertificates { get; set; } = false;

    /// <summary>FTP data connection mode: "AutoPassive" (default), "PASV", "EPSV", or "AutoActive".</summary>
    public string DataConnectionType { get; set; } = "AutoPassive";
}
