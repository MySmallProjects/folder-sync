using FolderSyncEr.Client.Sync.Conflicts;
using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.Conflicts)]
public sealed class ConflictTests
{
    private sealed class FixedChoicePromptHandler(ConflictResolutionChoice choice) : IConflictPromptHandler
    {
        public List<ConflictPromptInfo> Prompts { get; } = new();

        public Task<ConflictResolutionChoice> RequestResolutionAsync(ConflictPromptInfo prompt, CancellationToken cancellationToken)
        {
            Prompts.Add(prompt);
            return Task.FromResult(choice);
        }
    }

    /// <summary>
    /// 24. True edit-vs-edit conflict (KeepBoth):
    /// Both A and B sync notes.txt (v1). Both edit notes.txt with DIFFERENT content before syncing.
    /// A syncs first, then B syncs:
    /// - Verify ConflictDetected event ACTUALLY fires on B.
    /// - Verify B keeps server version at notes.txt AND creates "notes (conflict device-b ...).txt" with B's local content.
    /// - Verify neither client loses data.
    /// </summary>
    [Fact]
    public async Task T24_TrueEditVsEditConflict_KeepBoth_FiresConflictEventAndPreservesBothVersions()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.KeepBoth,
            clientBPolicy: ConflictPolicy.KeepBoth);

        var t0 = DateTime.UtcNow.AddMinutes(-10);
        await env.ClientA.WriteTextAsync("notes.txt", "Version 1 shared", t0);
        await env.SyncBothAsync();

        // Both clients edit the same file with divergent content
        await env.ClientA.WriteTextAsync("notes.txt", "Version 2 from Client A", DateTime.UtcNow.AddMinutes(-2));
        await env.ClientB.WriteTextAsync("notes.txt", "Version 2 from Client B", DateTime.UtcNow.AddMinutes(-1));

        // Client A pushes first
        var rA = await env.ClientA.SyncAsync();
        Assert.True(rA.Success, rA.ErrorMessage);
        Assert.Empty(env.ClientA.DetectedConflicts);

        // Client B syncs -> MUST detect conflict and keep both
        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);

        Assert.NotEmpty(env.ClientB.DetectedConflicts);
        Assert.Contains(env.ClientB.DetectedConflicts, c => c.Path == "notes.txt");

        // Primary file on B now has Client A's server version
        Assert.Equal("Version 2 from Client A", await env.ClientB.ReadTextAsync("notes.txt"));

        // Conflict copy on B preserves Client B's local version
        var conflictFiles = env.ClientB.GetConflictFiles();
        Assert.Single(conflictFiles);
        Assert.Contains("device-b", conflictFiles[0]);
        Assert.Equal("Version 2 from Client B", await env.ClientB.ReadTextAsync(conflictFiles[0]));
    }

    /// <summary>
    /// 25. False-conflict avoidance (identical concurrent edits):
    /// Both A and B edit notes.txt to the EXACT SAME content offline ->
    /// PolicyConflictResolver compares SHA-256 hashes, resolves as Skip, and creates ZERO conflict files.
    /// </summary>
    [Fact]
    public async Task T25_IdenticalConcurrentEdits_ProducesZeroConflictFiles()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.KeepBoth,
            clientBPolicy: ConflictPolicy.KeepBoth);

        await env.ClientA.WriteTextAsync("same.txt", "v1", DateTime.UtcNow.AddMinutes(-10));
        await env.SyncBothAsync();

        // Both clients write identical content with slightly different timestamps
        await env.ClientA.WriteTextAsync("same.txt", "identical v2 content", DateTime.UtcNow.AddMinutes(-2));
        await env.ClientB.WriteTextAsync("same.txt", "identical v2 content", DateTime.UtcNow.AddMinutes(-1));

        await env.SyncBothAsync();

        Assert.Empty(env.ClientA.GetConflictFiles());
        Assert.Empty(env.ClientB.GetConflictFiles());
        Assert.Equal("identical v2 content", await env.ClientA.ReadTextAsync("same.txt"));
        Assert.Equal("identical v2 content", await env.ClientB.ReadTextAsync("same.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 26. NewestWins policy:
    /// Both A and B edit report.txt with different content; A's mtime is older and B's mtime is newer ->
    /// verify the newer version (B) wins cleanly on both clients with no conflict copy.
    /// </summary>
    [Fact]
    public async Task T26_NewestWinsPolicy_NewerTimestampWinsCleanlyAcrossBothClients()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.NewestWins,
            clientBPolicy: ConflictPolicy.NewestWins);

        var t0 = DateTime.UtcNow.AddMinutes(-20);
        await env.ClientA.WriteTextAsync("report.txt", "v1 baseline", t0);
        await env.SyncBothAsync();

        var olderTime = DateTime.UtcNow.AddMinutes(-5);
        var newerTime = DateTime.UtcNow.AddMinutes(-1);
        await env.ClientA.WriteTextAsync("report.txt", "Older edit from A", olderTime);
        await env.ClientB.WriteTextAsync("report.txt", "Newer edit from B", newerTime);

        // A syncs first, then B syncs (B is newer so B should win), then A pulls B's winning version
        await env.SyncBothAsync();

        Assert.NotEmpty(env.ClientB.DetectedConflicts);
        Assert.Empty(env.ClientA.GetConflictFiles());
        Assert.Empty(env.ClientB.GetConflictFiles());
        Assert.Equal("Newer edit from B", await env.ClientA.ReadTextAsync("report.txt"));
        Assert.Equal("Newer edit from B", await env.ClientB.ReadTextAsync("report.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 27. Prompt policy (KeepLocal, KeepServer, KeepBoth):
    /// Inject a mock IConflictPromptHandler returning each choice and verify the exact
    /// resulting file contents on both clients and server.
    /// </summary>
    [Theory]
    [InlineData(ConflictResolutionChoice.KeepLocal)]
    [InlineData(ConflictResolutionChoice.KeepServer)]
    [InlineData(ConflictResolutionChoice.KeepBoth)]
    public async Task T27_PromptPolicy_HonorsUserResolutionChoice(ConflictResolutionChoice choice)
    {
        var promptHandler = new FixedChoicePromptHandler(choice);
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.KeepBoth,
            clientBPolicy: ConflictPolicy.Prompt,
            clientBPromptHandler: promptHandler);

        await env.ClientA.WriteTextAsync("prompted.txt", "v1", DateTime.UtcNow.AddMinutes(-10));
        await env.SyncBothAsync();

        await env.ClientA.WriteTextAsync("prompted.txt", "Server/ClientA version", DateTime.UtcNow.AddMinutes(-2));
        await env.ClientB.WriteTextAsync("prompted.txt", "Local/ClientB version", DateTime.UtcNow.AddMinutes(-1));

        await env.SyncBothAsync();

        Assert.Single(promptHandler.Prompts);
        Assert.Equal("prompted.txt", promptHandler.Prompts[0].Path);

        switch (choice)
        {
            case ConflictResolutionChoice.KeepLocal:
                Assert.Empty(env.ClientB.GetConflictFiles());
                Assert.Equal("Local/ClientB version", await env.ClientB.ReadTextAsync("prompted.txt"));
                Assert.Equal("Local/ClientB version", await env.ClientA.ReadTextAsync("prompted.txt"));
                await env.AssertConvergedAsync(checkServerMatches: true);
                break;

            case ConflictResolutionChoice.KeepServer:
                Assert.Empty(env.ClientB.GetConflictFiles());
                Assert.Equal("Server/ClientA version", await env.ClientB.ReadTextAsync("prompted.txt"));
                Assert.Equal("Server/ClientA version", await env.ClientA.ReadTextAsync("prompted.txt"));
                await env.AssertConvergedAsync(checkServerMatches: true);
                break;

            case ConflictResolutionChoice.KeepBoth:
                Assert.Equal("Server/ClientA version", await env.ClientB.ReadTextAsync("prompted.txt"));
                var conflictFiles = env.ClientB.GetConflictFiles();
                Assert.Single(conflictFiles);
                Assert.Equal("Local/ClientB version", await env.ClientB.ReadTextAsync(conflictFiles[0]));
                break;
        }
    }

    /// <summary>
    /// 28. Modify-vs-delete conflict:
    /// A edits file.txt while B deletes file.txt.
    /// Test both sync orders (B first then A, and A first then B) ->
    /// verify behavior is safe with no silent data loss of A's edit.
    /// </summary>
    [Theory]
    [InlineData(true)]  // Delete syncs first, then modify syncs
    [InlineData(false)] // Modify syncs first, then delete syncs
    public async Task T28_ModifyVsDeleteConflict_PreservesEditedDataWithoutSilentLoss(bool deleteSyncsFirst)
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.KeepBoth,
            clientBPolicy: ConflictPolicy.KeepBoth);

        await env.ClientA.WriteTextAsync("important.txt", "v1 original", DateTime.UtcNow.AddMinutes(-10));
        await env.SyncBothAsync();

        // A edits while B deletes
        await env.ClientA.WriteTextAsync("important.txt", "v2 critical user edit", DateTime.UtcNow.AddMinutes(-1));
        env.ClientB.DeleteFile("important.txt");

        if (deleteSyncsFirst)
        {
            var rB = await env.ClientB.SyncAsync();
            Assert.True(rB.Success, rB.ErrorMessage);
            var rA = await env.ClientA.SyncAsync();
            Assert.True(rA.Success, rA.ErrorMessage);
            await env.SyncBothAsync();
        }
        else
        {
            var rA = await env.ClientA.SyncAsync();
            Assert.True(rA.Success, rA.ErrorMessage);
            var rB = await env.ClientB.SyncAsync();
            Assert.True(rB.Success, rB.ErrorMessage);
            await env.SyncBothAsync();
        }

        // Verify the critical user edit was NOT silently lost: it must exist either at important.txt
        // or in a conflict file on Client A.
        var aHasPrimaryEdit = env.ClientA.FileExists("important.txt") &&
                              await env.ClientA.ReadTextAsync("important.txt") == "v2 critical user edit";
        var aHasConflictEdit = false;
        foreach (var cf in env.ClientA.GetConflictFiles())
        {
            if (await env.ClientA.ReadTextAsync(cf) == "v2 critical user edit")
                aHasConflictEdit = true;
        }

        Assert.True(aHasPrimaryEdit || aHasConflictEdit,
            "Client A's edited content ('v2 critical user edit') was silently lost in modify-vs-delete conflict!");
    }

    /// <summary>
    /// 29. Concurrent first-time creation (same path, different content):
    /// Neither client has new.txt yet; A creates it with "AAA" and B creates it with "BBB".
    /// Sync A, then B -> conflict fires and resolves per KeepBoth policy without losing either file.
    /// </summary>
    [Fact]
    public async Task T29_ConcurrentFirstTimeCreation_SamePathDifferentContent_FiresConflictAndPreservesBoth()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.KeepBoth,
            clientBPolicy: ConflictPolicy.KeepBoth);

        await env.ClientA.WriteTextAsync("new.txt", "AAA from Client A", DateTime.UtcNow.AddMinutes(-2));
        await env.ClientB.WriteTextAsync("new.txt", "BBB from Client B", DateTime.UtcNow.AddMinutes(-1));

        var rA = await env.ClientA.SyncAsync();
        Assert.True(rA.Success, rA.ErrorMessage);

        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);

        Assert.NotEmpty(env.ClientB.DetectedConflicts);
        Assert.Equal("AAA from Client A", await env.ClientB.ReadTextAsync("new.txt"));

        var conflictFiles = env.ClientB.GetConflictFiles();
        Assert.Single(conflictFiles);
        Assert.Equal("BBB from Client B", await env.ClientB.ReadTextAsync(conflictFiles[0]));
    }

    /// <summary>
    /// 36. Shared directory timestamp drift (false-conflict regression):
    /// Both A and B have the same folder (test/test2) with different directory LastModified timestamps
    /// (e.g. because child files were added/modified inside it). Verify syncing produces ZERO
    /// false directory conflicts and syncs child files cleanly.
    /// </summary>
    [Fact]
    public async Task T36_SharedDirectoryTimestampDrift_DoesNotTriggerFalseDirectoryConflict()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync(
            clientAPolicy: ConflictPolicy.KeepBoth,
            clientBPolicy: ConflictPolicy.KeepBoth);

        // Both clients create the same nested folder independently with different files and mtimes
        await env.ClientA.WriteTextAsync("test/test2/from-a.txt", "File from A");
        Directory.SetLastWriteTimeUtc(env.ClientA.GetFullPath("test/test2"), DateTime.UtcNow.AddDays(-1));

        await env.ClientB.WriteTextAsync("test/test2/from-b.txt", "File from B");
        Directory.SetLastWriteTimeUtc(env.ClientB.GetFullPath("test/test2"), DateTime.UtcNow);

        await env.SyncBothAsync();

        // Neither client should have any conflict files or directory conflicts
        Assert.Empty(env.ClientA.GetConflictFiles());
        Assert.Empty(env.ClientB.GetConflictFiles());
        Assert.DoesNotContain(env.ClientA.DetectedConflicts, c => c.Path == "test/test2");
        Assert.DoesNotContain(env.ClientB.DetectedConflicts, c => c.Path == "test/test2");

        Assert.True(env.ClientA.FileExists("test/test2/from-b.txt"));
        Assert.True(env.ClientB.FileExists("test/test2/from-a.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }
}
