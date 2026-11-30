using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FolderSyncEr.Client.Api;
using FolderSyncEr.Client.Platform;
using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Client.Sync.Coordinator;
using Microsoft.Extensions.Logging.Abstractions;
using Oire.SharpSync.Core;
using Oire.SharpSync.Storage;

namespace FolderSyncEr.EndToEndTests.Harness;

/// <summary>
/// Represents one complete, isolated FolderSyncEr client instance (folder, sharpsync.db,
/// secret store, AuthTokenManager, FileSyncApiClient, FaultInjectionHandler, and SyncCoordinator).
/// </summary>
public sealed class TestClientNode : IDisposable
{
    public string DeviceId { get; }
    public string SyncFolderPath { get; }
    public string SecretFilePath { get; }
    public FaultInjectionHandler Faults { get; }
    public ISecretStore SecretStore { get; }
    public AuthTokenManager TokenManager { get; }
    public FileSyncApiClient Api { get; }
    public SyncCoordinator Coordinator { get; }

    public ConcurrentQueue<FileConflictEventArgs> DetectedConflicts { get; } = new();
    public ConcurrentQueue<StorageProgressEventArgs> FileProgressEvents { get; } = new();

    private readonly HttpClient _httpClient;

    public TestClientNode(
        string deviceId,
        string syncFolderPath,
        string secretFilePath,
        HttpMessageHandler serverHandler,
        Uri serverBaseAddress,
        ConflictPolicy policy = ConflictPolicy.KeepBoth,
        IConflictPromptHandler? promptHandler = null)
    {
        DeviceId = deviceId;
        SyncFolderPath = syncFolderPath;
        SecretFilePath = secretFilePath;

        Directory.CreateDirectory(SyncFolderPath);

        SecretStore = new EncryptedFileFallbackSecretStore(secretFilePath);
        TokenManager = new AuthTokenManager(SecretStore, NullLogger<AuthTokenManager>.Instance);

        Faults = new FaultInjectionHandler { InnerHandler = serverHandler };
        var authHandler = new AuthHeaderHandler(TokenManager) { InnerHandler = Faults };

        _httpClient = new HttpClient(authHandler)
        {
            BaseAddress = serverBaseAddress,
            Timeout = TimeSpan.FromMinutes(2)
        };

        Api = new FileSyncApiClient(_httpClient, TokenManager, NullLogger<FileSyncApiClient>.Instance)
        {
            ServerUrl = serverBaseAddress.ToString().TrimEnd('/')
        };

        Coordinator = new SyncCoordinator(
            api: Api,
            localFolderPath: SyncFolderPath,
            deviceId: DeviceId,
            policy: policy,
            promptHandler: promptHandler,
            loggerFactory: NullLoggerFactory.Instance);

        Coordinator.ConflictDetected += (_, e) => DetectedConflicts.Enqueue(e);
        Coordinator.FileProgressChanged += (_, e) => FileProgressEvents.Enqueue(e);
    }

    public async Task LoginAsync(string username, string password)
    {
        // Pre-seed deterministic deviceId into secret store so each client has a unique DeviceId
        await SecretStore.SetSecretAsync("DeviceId", DeviceId);
        await Api.LoginAsync(username, password, $"Test-{DeviceId}");
    }

    public Task<ClientSyncResult> SyncAsync(CancellationToken ct = default)
        => Coordinator.RunSyncAsync(ct);

    public string GetFullPath(string relativePath)
        => Path.Combine(SyncFolderPath, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public async Task WriteTextAsync(string relativePath, string content, DateTime? lastWriteTimeUtc = null)
    {
        var fullPath = GetFullPath(relativePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (lastWriteTimeUtc.HasValue)
            File.SetLastWriteTimeUtc(fullPath, lastWriteTimeUtc.Value);
    }

    public async Task WriteBytesAsync(string relativePath, byte[] bytes, DateTime? lastWriteTimeUtc = null)
    {
        var fullPath = GetFullPath(relativePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(fullPath, bytes);
        if (lastWriteTimeUtc.HasValue)
            File.SetLastWriteTimeUtc(fullPath, lastWriteTimeUtc.Value);
    }

    public Task<string> ReadTextAsync(string relativePath)
        => File.ReadAllTextAsync(GetFullPath(relativePath));

    public Task<byte[]> ReadBytesAsync(string relativePath)
        => File.ReadAllBytesAsync(GetFullPath(relativePath));

    public bool FileExists(string relativePath)
        => File.Exists(GetFullPath(relativePath));

    public bool DirectoryExists(string relativePath)
        => Directory.Exists(GetFullPath(relativePath));

    public void CreateDirectory(string relativePath)
        => Directory.CreateDirectory(GetFullPath(relativePath));

    public void DeleteFile(string relativePath)
        => File.Delete(GetFullPath(relativePath));

    public void DeleteDirectory(string relativePath, bool recursive = true)
        => Directory.Delete(GetFullPath(relativePath), recursive);

    public void MoveFile(string fromRelativePath, string toRelativePath)
    {
        var toFull = GetFullPath(toRelativePath);
        var dir = Path.GetDirectoryName(toFull);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.Move(GetFullPath(fromRelativePath), toFull, overwrite: true);
    }

    public DateTime GetLastWriteTimeUtc(string relativePath)
        => File.GetLastWriteTimeUtc(GetFullPath(relativePath));

    public string ComputeSha256Hex(string relativePath)
    {
        using var stream = File.OpenRead(GetFullPath(relativePath));
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public IReadOnlyList<string> GetRelativeFiles()
    {
        return Directory.EnumerateFiles(SyncFolderPath, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SyncFolderPath, f).Replace('\\', '/'))
            .Where(rel => !rel.StartsWith(".foldersyncer/", StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(rel, ".foldersyncer", StringComparison.OrdinalIgnoreCase))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<string> GetRelativeDirectories()
    {
        return Directory.EnumerateDirectories(SyncFolderPath, "*", SearchOption.AllDirectories)
            .Select(d => Path.GetRelativePath(SyncFolderPath, d).Replace('\\', '/'))
            .Where(rel => !rel.StartsWith(".foldersyncer/", StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(rel, ".foldersyncer", StringComparison.OrdinalIgnoreCase))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<string> GetConflictFiles()
    {
        return GetRelativeFiles()
            .Where(rel => rel.Contains(" (conflict ", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public IReadOnlyList<string> GetTrashFiles()
    {
        var trashDir = Path.Combine(SyncFolderPath, ".foldersyncer", "trash");
        if (!Directory.Exists(trashDir))
            return Array.Empty<string>();

        return Directory.EnumerateFiles(trashDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(trashDir, f).Replace('\\', '/'))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<string> GetTempFiles()
    {
        var tmpDir = Path.Combine(SyncFolderPath, ".foldersyncer", "tmp");
        if (!Directory.Exists(tmpDir))
            return Array.Empty<string>();

        return Directory.EnumerateFiles(tmpDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(tmpDir, f).Replace('\\', '/'))
            .ToList();
    }

    public void Dispose()
    {
        Coordinator.Dispose();
        _httpClient.Dispose();
        Faults.Dispose();
    }
}
