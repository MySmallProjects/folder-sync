using System.Net;
using FolderSyncEr.Client.Api;
using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.NetworkFaults)]
public sealed class NetworkFaultsTests
{
    /// <summary>
    /// 15. Mid-upload internet drop + resume:
    /// Start uploading a large file from A, sever A's connection partway through (after ~30% of bytes):
    /// - Verify server does NOT expose a corrupted/partial file to Client B.
    /// - Verify A's sync DB does NOT falsely mark the file as synced.
    /// - Reconnect A, sync A then B -> file completes cleanly on B and matches original SHA-256.
    /// </summary>
    [Fact]
    public async Task T15_MidUploadNetworkDrop_NoCorruptFileExposed_ResumesCleanlyOnReconnect()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var data = new byte[2 * 1024 * 1024]; // 2 MB
        new Random(777).NextBytes(data);
        await env.ClientA.WriteBytesAsync("uploads/big-upload.bin", data);

        // Drop Client A's upload after 600 KB (~30%)
        env.ClientA.Faults.AbortNextUploadAfterBytes(600 * 1024, "big-upload.bin");

        var failedRun = await env.ClientA.SyncAsync();
        Assert.False(failedRun.Success);

        // Client B syncs while A's upload failed -> B must NOT receive a partial/corrupted file
        var rB1 = await env.ClientB.SyncAsync();
        Assert.True(rB1.Success, rB1.ErrorMessage);
        Assert.False(env.ClientB.FileExists("uploads/big-upload.bin"), "Corrupted/partial upload must not appear on ClientB");

        // Now network is restored -> A retries and B downloads the complete intact file
        await env.SyncBothAsync();

        Assert.True(env.ClientB.FileExists("uploads/big-upload.bin"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 16. Mid-download internet drop + resume:
    /// Client A has uploaded a large file; Client B starts downloading and loses connection partway through:
    /// - Verify B's local file is NOT left half-written (atomic write via .foldersyncer/tmp/).
    /// - Reconnect B and sync -> B finishes downloading intact with matching SHA-256.
    /// </summary>
    [Fact]
    public async Task T16_MidDownloadNetworkDrop_NoHalfWrittenFile_ResumesCleanlyOnReconnect()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var data = new byte[2 * 1024 * 1024]; // 2 MB
        new Random(888).NextBytes(data);
        await env.ClientA.WriteBytesAsync("downloads/big-download.bin", data);

        var rA = await env.ClientA.SyncAsync();
        Assert.True(rA.Success, rA.ErrorMessage);

        // Drop Client B's download after 512 KB (~25%)
        env.ClientB.Faults.AbortNextDownloadAfterBytes(512 * 1024);

        var failedDownload = await env.ClientB.SyncAsync();
        Assert.False(failedDownload.Success);
        Assert.False(env.ClientB.FileExists("downloads/big-download.bin"), "Half-written download must not be committed to working tree");
        Assert.Empty(env.ClientB.GetTempFiles());

        // Reconnect and sync B -> completes cleanly with full integrity
        var rB2 = await env.ClientB.SyncAsync();
        Assert.True(rB2.Success, rB2.ErrorMessage);

        Assert.True(env.ClientB.FileExists("downloads/big-download.bin"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 17. Server unavailable mid-batch:
    /// Drop connection after 2 of 5 files upload -> first 2 are persisted,
    /// remaining 3 retry and succeed on next sync after reconnect, no duplicates or corruption.
    /// </summary>
    [Fact]
    public async Task T17_ServerUnavailableMidBatch_RemainingFilesRetryAndSucceedAfterReconnect()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        for (int i = 1; i <= 5; i++)
            await env.ClientA.WriteTextAsync($"batch/file-{i}.txt", $"Batch file content #{i}");

        int uploadCount = 0;
        env.ClientA.Faults.FailNextRequestWithException(req =>
        {
            if ((req.Method == HttpMethod.Put || req.Method == HttpMethod.Post) &&
                req.RequestUri!.PathAndQuery.Contains("api/files", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Increment(ref uploadCount) >= 3)
                {
                    env.ClientA.Faults.GoOffline();
                    return true;
                }
            }
            return false;
        }, new HttpRequestException("Simulated network drop mid-batch"));

        var interrupted = await env.ClientA.SyncAsync();
        Assert.False(interrupted.Success);

        // Reconnect and sync both
        env.ClientA.Faults.GoOnline();
        await env.SyncBothAsync();

        Assert.Equal(5, env.ClientB.GetRelativeFiles().Count);
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 18. Transient 500/503 and recovery:
    /// Inject a transient server 503 error on one file -> verify RunFailureRegistry prevents
    /// committing bad state for that item while unaffected files still sync, and the failed file
    /// succeeds on the next run.
    /// </summary>
    [Fact]
    public async Task T18_Transient503Error_UnaffectedFilesSyncAndFailedFileRetriesNextRun()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("ok-file.txt", "I should upload cleanly");
        await env.ClientA.WriteTextAsync("flaky-file.txt", "I fail once with 503");

        // Fail the first upload attempt for flaky-file.txt with 503
        env.ClientA.Faults.FailNextRequestWithStatus(
            req => (req.Method == HttpMethod.Put || req.Method == HttpMethod.Post) &&
                   Uri.UnescapeDataString(req.RequestUri?.PathAndQuery ?? "").Contains("flaky-file.txt", StringComparison.OrdinalIgnoreCase),
            HttpStatusCode.ServiceUnavailable);

        var run1 = await env.ClientA.SyncAsync();
        Assert.False(run1.Success);

        // Unaffected file already made it to server and syncs to Client B
        var rB1 = await env.ClientB.SyncAsync();
        Assert.True(rB1.Success, rB1.ErrorMessage);
        Assert.True(env.ClientB.FileExists("ok-file.txt"));
        Assert.False(env.ClientB.FileExists("flaky-file.txt"));

        // Next sync retries flaky-file.txt and converges
        await env.SyncBothAsync();
        Assert.True(env.ClientB.FileExists("flaky-file.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 19. Access token expiry mid-sync:
    /// Expire the JWT access token before/during a sync -> AuthHeaderHandler refreshes seamlessly
    /// and sync completes without data loss.
    /// </summary>
    [Fact]
    public async Task T19_AccessTokenExpiry_RefreshesSeamlesslyAndCompletesSync()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("before-expiry.txt", "Before expiry");
        await env.SyncBothAsync();

        // Force Client A's cached access token to look expired (keeping valid refresh token)
        var current = await env.ClientA.TokenManager.GetSessionAsync();
        Assert.NotNull(current);
        await env.ClientA.TokenManager.SaveSessionAsync(new AuthSession
        {
            ServerUrl = current!.ServerUrl,
            AccessToken = "expired.invalid.token",
            AccessTokenExpiresUtc = DateTime.UtcNow.AddMinutes(-5),
            RefreshToken = current.RefreshToken,
            RefreshTokenExpiresUtc = current.RefreshTokenExpiresUtc,
            DeviceId = current.DeviceId,
            Username = current.Username,
            Role = current.Role
        });

        await env.ClientA.WriteTextAsync("after-expiry.txt", "Synced after token refresh");
        await env.SyncBothAsync();

        Assert.True(env.ClientB.FileExists("after-expiry.txt"));
        Assert.Equal("Synced after token refresh", await env.ClientB.ReadTextAsync("after-expiry.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }
}
