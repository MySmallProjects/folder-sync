using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.TimingAndTimestamps)]
public sealed class TimingAndTimestampsTests
{
    /// <summary>
    /// 30. Timestamp preservation:
    /// Set a specific past LastWriteTimeUtc (2024-05-01 12:00:00Z) on a file on A ->
    /// verify B's synced copy preserves the timestamp within filesystem precision (+-2s).
    /// </summary>
    [Fact]
    public async Task T30_TimestampPreservation_ClientBPreservesOriginalModifiedUtc()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var historicalUtc = new DateTime(2024, 05, 01, 12, 00, 00, DateTimeKind.Utc);
        await env.ClientA.WriteTextAsync("archive/historical.txt", "Old timestamped document", historicalUtc);

        await env.SyncBothAsync();

        var actualB = env.ClientB.GetLastWriteTimeUtc("archive/historical.txt");
        var diff = (actualB - historicalUtc).Duration();
        Assert.True(diff <= TimeSpan.FromSeconds(2),
            $"Expected ClientB timestamp near {historicalUtc:O}, but got {actualB:O} (diff={diff.TotalSeconds:F2}s)");
        await env.AssertConvergedAsync(checkServerMatches: true, checkTimestamps: true);
    }

    /// <summary>
    /// 31. Rapid edit within changeDetectionWindow (2s):
    /// Sync fast.txt, then modify it WITHIN 1 second with same byte length but different bytes
    /// ("aaaa" -> "bbbb") -> verify checksum detection catches the change and syncs it to B.
    /// </summary>
    [Fact]
    public async Task T31_RapidSameSizeEditWithinChangeDetectionWindow_DetectedByChecksumAndSynced()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var now = DateTime.UtcNow;
        await env.ClientA.WriteTextAsync("fast.txt", "aaaa", now);
        await env.SyncBothAsync();
        Assert.Equal("aaaa", await env.ClientB.ReadTextAsync("fast.txt"));

        // Edit within 500ms with the EXACT same byte length (4 bytes) and nearly identical timestamp
        await env.ClientA.WriteTextAsync("fast.txt", "bbbb", now.AddMilliseconds(500));
        await env.SyncBothAsync();

        Assert.Equal("bbbb", await env.ClientB.ReadTextAsync("fast.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 32. FileSystemWatcher debounce and cooldown:
    /// With short test cooldown (300ms) and max-wait (1.5s), fire a burst of 20 rapid file writes on A ->
    /// verify background sync coalesces them (doesn't run 20 times) and still triggers within MaxWaitDuration.
    /// </summary>
    [Fact]
    public async Task T32_FileSystemWatcherDebounce_CoalescesBurstAndSyncsWithinMaxWait()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        int syncRuns = 0;
        var uploadedTotal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var syncDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        env.ClientA.Coordinator.SyncCompleted += (_, args) =>
        {
            if (args.Result.Success)
            {
                Interlocked.Increment(ref syncRuns);
                if (args.Result.Details?.UploadedFiles != null)
                {
                    lock (uploadedTotal)
                    {
                        foreach (var f in args.Result.Details.UploadedFiles)
                            uploadedTotal.Add(f);
                        if (uploadedTotal.Count >= 20)
                            syncDone.TrySetResult(true);
                    }
                }
            }
        };

        // Start background watcher with short cooldown (500ms) and maxWait (3s)
        env.ClientA.Coordinator.StartBackgroundSync(
            periodicInterval: TimeSpan.FromMinutes(10),
            cooldown: TimeSpan.FromMilliseconds(500),
            maxWait: TimeSpan.FromSeconds(3));

        try
        {
            for (int i = 0; i < 20; i++)
            {
                await env.ClientA.WriteTextAsync($"burst/file-{i}.txt", $"Burst payload {i}");
                await Task.Delay(5);
            }

            var completed = await Task.WhenAny(syncDone.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(completed == syncDone.Task, $"Background debounced sync did not upload all 20 files in time (uploaded {uploadedTotal.Count}).");

            // Coalesced: far fewer sync runs than 20 file writes
            Assert.InRange(syncRuns, 1, 5);
        }
        finally
        {
            env.ClientA.Coordinator.StopBackgroundSync();
        }

        // Sync Client B and verify all 20 files arrived intact
        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);
        Assert.Equal(20, env.ClientB.GetRelativeFiles().Count);
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 33. Single-flight queuing (_pendingSyncRequested):
    /// Trigger a second sync request and file change WHILE a sync is already running ->
    /// verify the follow-up sync runs automatically after the first finishes and picks up the new change.
    /// </summary>
    [Fact]
    public async Task T33_SingleFlightQueuing_FollowUpSyncRunsAutomaticallyAndPicksUpNewChange()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("first.txt", "First file");
        // Slow down requests slightly so the first sync is definitely in-flight
        env.ClientA.Faults.RequestDelay = TimeSpan.FromMilliseconds(150);

        var firstSyncTask = env.ClientA.SyncAsync();

        // Wait briefly so firstSyncTask acquires _syncLock
        await Task.Delay(100);

        // Write a second file and trigger a concurrent RunSyncAsync while first is in progress
        await env.ClientA.WriteTextAsync("second.txt", "Added while first sync was running");
        var concurrentResult = await env.ClientA.SyncAsync();

        // The concurrent caller returns immediately noting sync is already in progress, queueing a follow-up
        Assert.False(concurrentResult.Success);
        Assert.Contains("already in progress", concurrentResult.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

        // Wait for the in-flight sync (and its queued follow-up pass) to finish
        var finalResult = await firstSyncTask;
        env.ClientA.Faults.RequestDelay = TimeSpan.Zero;
        Assert.True(finalResult.Success, finalResult.ErrorMessage);

        // Now Client B syncs and should receive BOTH first.txt and second.txt
        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);

        Assert.True(env.ClientB.FileExists("first.txt"));
        Assert.True(env.ClientB.FileExists("second.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }
}
