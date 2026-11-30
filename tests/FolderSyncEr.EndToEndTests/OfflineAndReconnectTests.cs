using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.OfflineAndReconnect)]
public sealed class OfflineAndReconnectTests
{
    /// <summary>
    /// 20. Offline mixed operations on one client:
    /// Disconnect A, then on A: copy new files, delete an existing file, copy another file,
    /// edit an existing file, delete-and-recreate a file with new content.
    /// Reconnect A, sync A then B -> B matches A's final state exactly (integrity + folder structure).
    /// </summary>
    [Fact]
    public async Task T20_OfflineMixedOperationsOnClientA_ReconnectSyncsExactFinalState()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        // Initial synced baseline
        var baselineTime = DateTime.UtcNow.AddMinutes(-10);
        await env.ClientA.WriteTextAsync("keep.txt", "unchanged", baselineTime);
        await env.ClientA.WriteTextAsync("edit-me.txt", "original version", baselineTime);
        await env.ClientA.WriteTextAsync("delete-me.txt", "will be deleted offline", baselineTime);
        await env.ClientA.WriteTextAsync("recreate-me.txt", "old incarnation", baselineTime);
        await env.SyncBothAsync();
        await env.AssertConvergedAsync();

        // Disconnect Client A
        env.ClientA.Faults.GoOffline();

        // Attempt a sync while offline -> fails gracefully
        var offlineSync = await env.ClientA.SyncAsync();
        Assert.False(offlineSync.Success);

        // Perform a chain of mutations while offline
        await env.ClientA.WriteTextAsync("new/added-1.txt", "Added offline 1");
        env.ClientA.DeleteFile("delete-me.txt");
        await env.ClientA.WriteTextAsync("new/sub/added-2.txt", "Added offline 2");
        await env.ClientA.WriteTextAsync("edit-me.txt", "edited while offline!", DateTime.UtcNow);
        env.ClientA.DeleteFile("recreate-me.txt");
        await env.ClientA.WriteTextAsync("recreate-me.txt", "brand new incarnation", DateTime.UtcNow);

        // Reconnect Client A and sync
        env.ClientA.Faults.GoOnline();
        await env.SyncBothAsync();

        Assert.True(env.ClientB.FileExists("keep.txt"));
        Assert.False(env.ClientB.FileExists("delete-me.txt"));
        Assert.Equal("edited while offline!", await env.ClientB.ReadTextAsync("edit-me.txt"));
        Assert.Equal("brand new incarnation", await env.ClientB.ReadTextAsync("recreate-me.txt"));
        Assert.Equal("Added offline 1", await env.ClientB.ReadTextAsync("new/added-1.txt"));
        Assert.Equal("Added offline 2", await env.ClientB.ReadTextAsync("new/sub/added-2.txt"));

        await env.AssertConvergedAsync(checkServerMatches: true, checkEmptyDirectories: true);
    }

    /// <summary>
    /// 21. Offline operations on BOTH clients (non-overlapping paths):
    /// Disconnect both A and B; A creates/edits/deletes set X while B creates/edits/deletes set Y.
    /// Reconnect both and sync -> both converge to X U Y with 0 conflicts.
    /// </summary>
    [Fact]
    public async Task T21_OfflineOperationsOnBothClients_NonOverlappingPathsConvergeWithZeroConflicts()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var t0 = DateTime.UtcNow.AddMinutes(-10);
        await env.ClientA.WriteTextAsync("x/edit-a.txt", "a-v1", t0);
        await env.ClientA.WriteTextAsync("x/del-a.txt", "bye-a", t0);
        await env.ClientA.WriteTextAsync("y/edit-b.txt", "b-v1", t0);
        await env.ClientA.WriteTextAsync("y/del-b.txt", "bye-b", t0);
        await env.SyncBothAsync();

        // Both clients go offline
        env.ClientA.Faults.GoOffline();
        env.ClientB.Faults.GoOffline();

        // Mutations on A (set X)
        await env.ClientA.WriteTextAsync("x/new-a.txt", "created offline on A");
        await env.ClientA.WriteTextAsync("x/edit-a.txt", "a-v2-offline", DateTime.UtcNow);
        env.ClientA.DeleteFile("x/del-a.txt");

        // Mutations on B (set Y)
        await env.ClientB.WriteTextAsync("y/new-b.txt", "created offline on B");
        await env.ClientB.WriteTextAsync("y/edit-b.txt", "b-v2-offline", DateTime.UtcNow);
        env.ClientB.DeleteFile("y/del-b.txt");

        // Both reconnect and sync
        env.ClientA.Faults.GoOnline();
        env.ClientB.Faults.GoOnline();
        await env.SyncBothAsync();

        Assert.Empty(env.ClientA.DetectedConflicts);
        Assert.Empty(env.ClientB.DetectedConflicts);
        Assert.False(env.ClientA.FileExists("x/del-a.txt"));
        Assert.False(env.ClientA.FileExists("y/del-b.txt"));
        Assert.Equal("a-v2-offline", await env.ClientB.ReadTextAsync("x/edit-a.txt"));
        Assert.Equal("b-v2-offline", await env.ClientA.ReadTextAsync("y/edit-b.txt"));

        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 22. Offline delete-then-recreate same path:
    /// While offline, A deletes doc.txt and creates a brand new doc.txt with different content.
    /// Reconnect and sync -> B receives the new doc.txt (does not accidentally delete it).
    /// </summary>
    [Fact]
    public async Task T22_OfflineDeleteThenRecreateSamePath_SyncsNewContentWithoutDeleting()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("doc.txt", "First life", DateTime.UtcNow.AddMinutes(-5));
        await env.SyncBothAsync();

        env.ClientA.Faults.GoOffline();
        env.ClientA.DeleteFile("doc.txt");
        await env.ClientA.WriteTextAsync("doc.txt", "Second life with completely new content", DateTime.UtcNow);
        env.ClientA.Faults.GoOnline();

        await env.SyncBothAsync();

        Assert.True(env.ClientB.FileExists("doc.txt"));
        Assert.Equal("Second life with completely new content", await env.ClientB.ReadTextAsync("doc.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 23. Offline folder delete and recreate:
    /// While offline, A deletes a folder containing 5 files and recreates it with 2 different files ->
    /// B converges to the exact 2 new files.
    /// </summary>
    [Fact]
    public async Task T23_OfflineFolderDeleteAndRecreate_ClientBConvergesToExactNewFiles()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        for (int i = 1; i <= 5; i++)
            await env.ClientA.WriteTextAsync($"workspace/old-{i}.txt", $"Old file {i}");
        await env.SyncBothAsync();
        Assert.Equal(5, env.ClientB.GetRelativeFiles().Count);

        env.ClientA.Faults.GoOffline();
        env.ClientA.DeleteDirectory("workspace", recursive: true);
        await env.ClientA.WriteTextAsync("workspace/fresh-1.txt", "Fresh 1");
        await env.ClientA.WriteTextAsync("workspace/fresh-2.txt", "Fresh 2");
        env.ClientA.Faults.GoOnline();

        await env.SyncBothAsync();

        Assert.Equal(new[] { "workspace/fresh-1.txt", "workspace/fresh-2.txt" }, env.ClientB.GetRelativeFiles());
        await env.AssertConvergedAsync(checkServerMatches: true);
    }
}
