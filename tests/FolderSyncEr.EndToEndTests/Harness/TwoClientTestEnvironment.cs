using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.Server.Data;
using FolderSyncEr.Server.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FolderSyncEr.EndToEndTests.Harness;

/// <summary>
/// Self-contained 1-Server + 2-Client end-to-end test environment.
/// Each test creates its own isolated SQLite server database, blob storage directory,
/// and two independent client sync folders with real SyncCoordinator instances.
/// </summary>
public sealed class TwoClientTestEnvironment : IAsyncDisposable
{
    public const string AdminUsername = "e2eadmin";
    public const string AdminPassword = "AdminPassword123!";

    public string RootTempPath { get; }
    public EndToEndServerFactory ServerFactory { get; }
    public TestClientNode ClientA { get; }
    public TestClientNode ClientB { get; }

    private TwoClientTestEnvironment(
        string rootTempPath,
        EndToEndServerFactory serverFactory,
        TestClientNode clientA,
        TestClientNode clientB)
    {
        RootTempPath = rootTempPath;
        ServerFactory = serverFactory;
        ClientA = clientA;
        ClientB = clientB;
    }

    public static async Task<TwoClientTestEnvironment> CreateAsync(
        ConflictPolicy clientAPolicy = ConflictPolicy.KeepBoth,
        ConflictPolicy clientBPolicy = ConflictPolicy.KeepBoth,
        IConflictPromptHandler? clientAPromptHandler = null,
        IConflictPromptHandler? clientBPromptHandler = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"fse_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        var serverFactory = new EndToEndServerFactory(Path.Combine(root, "server"));
        // Force server initialization
        _ = serverFactory.Server;

        var clientA = new TestClientNode(
            deviceId: "device-a",
            syncFolderPath: Path.Combine(root, "clientA"),
            secretFilePath: Path.Combine(root, "secrets-a.dat"),
            serverHandler: serverFactory.Server.CreateHandler(),
            serverBaseAddress: serverFactory.Server.BaseAddress,
            policy: clientAPolicy,
            promptHandler: clientAPromptHandler);

        var clientB = new TestClientNode(
            deviceId: "device-b",
            syncFolderPath: Path.Combine(root, "clientB"),
            secretFilePath: Path.Combine(root, "secrets-b.dat"),
            serverHandler: serverFactory.Server.CreateHandler(),
            serverBaseAddress: serverFactory.Server.BaseAddress,
            policy: clientBPolicy,
            promptHandler: clientBPromptHandler);

        await clientA.LoginAsync(AdminUsername, AdminPassword);
        await clientB.LoginAsync(AdminUsername, AdminPassword);

        return new TwoClientTestEnvironment(root, serverFactory, clientA, clientB);
    }

    /// <summary>
    /// Runs a full convergence cycle: A -> B -> A so bidirectional changes settle on both clients.
    /// </summary>
    public async Task SyncBothAsync(CancellationToken ct = default)
    {
        var r1 = await ClientA.SyncAsync(ct);
        Assert.True(r1.Success, $"ClientA first sync failed: {r1.ErrorMessage}");

        var r2 = await ClientB.SyncAsync(ct);
        Assert.True(r2.Success, $"ClientB sync failed: {r2.ErrorMessage}");

        var r3 = await ClientA.SyncAsync(ct);
        Assert.True(r3.Success, $"ClientA settle sync failed: {r3.ErrorMessage}");
    }

    /// <summary>
    /// Verifies that ClientA, ClientB, and Server have converged to identical files,
    /// identical SHA-256 hashes, clean temp directories, and optionally identical folder structure & timestamps.
    /// </summary>
    public async Task AssertConvergedAsync(
        bool checkServerMatches = true,
        bool checkEmptyDirectories = false,
        bool checkTimestamps = false,
        TimeSpan? timestampTolerance = null,
        bool allowConflictFiles = false)
    {
        var filesA = ClientA.GetRelativeFiles()
            .Where(f => allowConflictFiles || !f.Contains(" (conflict ", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var filesB = ClientB.GetRelativeFiles()
            .Where(f => allowConflictFiles || !f.Contains(" (conflict ", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!allowConflictFiles)
        {
            Assert.Empty(ClientA.GetConflictFiles());
            Assert.Empty(ClientB.GetConflictFiles());
        }

        Assert.Equal(filesA, filesB);

        var tolerance = timestampTolerance ?? TimeSpan.FromSeconds(3);
        foreach (var relPath in filesA)
        {
            var hashA = ClientA.ComputeSha256Hex(relPath);
            var hashB = ClientB.ComputeSha256Hex(relPath);
            Assert.True(
                string.Equals(hashA, hashB, StringComparison.OrdinalIgnoreCase),
                $"SHA-256 mismatch on '{relPath}': ClientA={hashA}, ClientB={hashB}");

            if (checkTimestamps)
            {
                var timeA = ClientA.GetLastWriteTimeUtc(relPath);
                var timeB = ClientB.GetLastWriteTimeUtc(relPath);
                var diff = (timeA - timeB).Duration();
                Assert.True(
                    diff <= tolerance,
                    $"Timestamp mismatch on '{relPath}': ClientA={timeA:O}, ClientB={timeB:O}, diff={diff.TotalSeconds:F2}s");
            }
        }

        if (checkEmptyDirectories)
        {
            var dirsA = ClientA.GetRelativeDirectories();
            var dirsB = ClientB.GetRelativeDirectories();
            Assert.Equal(dirsA, dirsB);
        }

        // No lingering temp files from atomic writes
        Assert.Empty(ClientA.GetTempFiles());
        Assert.Empty(ClientB.GetTempFiles());

        if (checkServerMatches)
        {
            var serverList = await ClientA.Api.ListFilesAsync(includeDeleted: false, limit: 1000);
            var serverFiles = serverList.Items
                .Where(i => !i.IsDirectory && !i.IsDeleted)
                .OrderBy(i => i.Path, StringComparer.Ordinal)
                .ToList();

            var nonConflictFilesA = ClientA.GetRelativeFiles()
                .Where(f => !f.Contains(" (conflict ", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.Equal(nonConflictFilesA, serverFiles.Select(f => f.Path).ToList());

            foreach (var sf in serverFiles)
            {
                var localHash = ClientA.ComputeSha256Hex(sf.Path);
                Assert.True(
                    string.Equals(localHash, sf.Sha256, StringComparison.OrdinalIgnoreCase),
                    $"Server SHA-256 mismatch on '{sf.Path}': ClientA={localHash}, Server={sf.Sha256}");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        ClientA.Dispose();
        ClientB.Dispose();
        ServerFactory.Dispose();

        if (Directory.Exists(RootTempPath))
        {
            try { Directory.Delete(RootTempPath, recursive: true); } catch { }
        }

        return ValueTask.CompletedTask;
    }

    public sealed class EndToEndServerFactory : WebApplicationFactory<Program>
    {
        public string ServerRootPath { get; }
        public string DbPath => Path.Combine(ServerRootPath, "e2e-server.db");
        public string StoragePath => Path.Combine(ServerRootPath, "storage");

        public EndToEndServerFactory(string serverRootPath)
        {
            ServerRootPath = serverRootPath;
            Directory.CreateDirectory(ServerRootPath);
            Directory.CreateDirectory(StoragePath);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={DbPath}",
                    ["Storage:RootPath"] = StoragePath,
                    ["Bootstrap:AdminUsername"] = AdminUsername,
                    ["Bootstrap:AdminPassword"] = AdminPassword
                });
            });

            builder.ConfigureServices(services =>
            {
                var dbOptions = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<ServerDbContext>));
                if (dbOptions != null) services.Remove(dbOptions);

                services.AddDbContext<ServerDbContext>(options =>
                {
                    options.UseSqlite($"Data Source={DbPath}");
                });

                var blobDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IBlobStorageService));
                if (blobDescriptor != null) services.Remove(blobDescriptor);

                services.AddSingleton<IBlobStorageService>(sp =>
                {
                    var config = sp.GetRequiredService<IConfiguration>();
                    var logger = sp.GetRequiredService<ILogger<BlobStorageService>>();
                    return new BlobStorageService(config, logger);
                });
            });

            builder.UseEnvironment("Testing");
        }
    }
}
