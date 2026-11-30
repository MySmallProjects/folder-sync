using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.CoreSync)]
public sealed class CoreSyncTests
{
    /// <summary>
    /// 1. Single file create (A -> B):
    /// Copy a file into Client A, sync A then B -> appears on Client B with identical SHA-256 hash,
    /// size, and preserved modified timestamp.
    /// </summary>
    [Fact]
    public async Task T01_SingleFileCreate_AppearsOnClientB_WithIntegrityAndTimestamp()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var expectedTime = new DateTime(2025, 06, 15, 10, 30, 00, DateTimeKind.Utc);
        await env.ClientA.WriteTextAsync("hello.txt", "Hello from Client A!", expectedTime);

        var rA = await env.ClientA.SyncAsync();
        Assert.True(rA.Success, rA.ErrorMessage);

        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);

        Assert.True(env.ClientB.FileExists("hello.txt"));
        Assert.Equal("Hello from Client A!", await env.ClientB.ReadTextAsync("hello.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true, checkTimestamps: true);
    }

    /// <summary>
    /// 2. Bidirectional sync (A <-> B):
    /// Create a.txt on A and b.txt on B simultaneously, sync both -> both clients end up with both files,
    /// zero conflicts.
    /// </summary>
    [Fact]
    public async Task T02_BidirectionalSync_BothClientsConvergeWithZeroConflicts()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("a.txt", "Created on Client A");
        await env.ClientB.WriteTextAsync("b.txt", "Created on Client B");

        await env.SyncBothAsync();

        Assert.True(env.ClientA.FileExists("a.txt"));
        Assert.True(env.ClientA.FileExists("b.txt"));
        Assert.True(env.ClientB.FileExists("a.txt"));
        Assert.True(env.ClientB.FileExists("b.txt"));
        Assert.Empty(env.ClientA.DetectedConflicts);
        Assert.Empty(env.ClientB.DetectedConflicts);
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 3. File modification propagation:
    /// Edit a synced file on A (larger, smaller, and same-size-different-content edits) ->
    /// updates cleanly on B with matching hash and newer timestamp.
    /// </summary>
    [Fact]
    public async Task T03_FileModificationPropagation_LargerSmallerAndSameSizeEdits()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        // Initial version
        var t1 = DateTime.UtcNow.AddMinutes(-10);
        await env.ClientA.WriteTextAsync("editable.txt", "v1-initial", t1);
        await env.SyncBothAsync();
        await env.AssertConvergedAsync();

        // Larger edit
        var t2 = DateTime.UtcNow.AddMinutes(-5);
        await env.ClientA.WriteTextAsync("editable.txt", "v2-this-content-is-much-longer-than-before", t2);
        await env.SyncBothAsync();
        Assert.Equal("v2-this-content-is-much-longer-than-before", await env.ClientB.ReadTextAsync("editable.txt"));
        await env.AssertConvergedAsync();

        // Smaller edit
        var t3 = DateTime.UtcNow.AddMinutes(-2);
        await env.ClientA.WriteTextAsync("editable.txt", "v3-sm", t3);
        await env.SyncBothAsync();
        Assert.Equal("v3-sm", await env.ClientB.ReadTextAsync("editable.txt"));
        await env.AssertConvergedAsync();

        // Same-size different-content edit
        var t4 = DateTime.UtcNow;
        await env.ClientA.WriteTextAsync("editable.txt", "v4-XX", t4);
        await env.SyncBothAsync();
        Assert.Equal("v4-XX", await env.ClientB.ReadTextAsync("editable.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true, checkTimestamps: true);
    }

    /// <summary>
    /// 4. File deletion propagation:
    /// Delete a synced file on A -> removed from B's working tree (and moved to B's .foldersyncer/trash/),
    /// tombstoned on server.
    /// </summary>
    [Fact]
    public async Task T04_FileDeletionPropagation_RemovesFromClientBAndTombstonesOnServer()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("to-delete.txt", "Goodbye world");
        await env.SyncBothAsync();
        Assert.True(env.ClientB.FileExists("to-delete.txt"));

        env.ClientA.DeleteFile("to-delete.txt");
        await env.SyncBothAsync();

        Assert.False(env.ClientA.FileExists("to-delete.txt"));
        Assert.False(env.ClientB.FileExists("to-delete.txt"));
        Assert.NotEmpty(env.ClientB.GetTrashFiles());

        var deletedOnServer = await env.ClientA.Api.ListDeletedItemsAsync();
        Assert.Contains(deletedOnServer, d => d.Path == "to-delete.txt");

        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 5. Folder with multiple files:
    /// Copy a nested folder tree (3+ levels deep, mixed files) into A ->
    /// exact directory hierarchy and all files appear intact on B.
    /// </summary>
    [Fact]
    public async Task T05_FolderWithMultipleFiles_NestedTreeSyncsIntact()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var files = new Dictionary<string, string>
        {
            ["project/README.md"] = "# Project",
            ["project/src/main.cs"] = "Console.WriteLine(1);",
            ["project/src/utils/math.cs"] = "int Add(int a, int b) => a + b;",
            ["project/src/utils/deep/level4/config.json"] = "{\"debug\":true}",
            ["project/docs/guide.txt"] = "User guide content"
        };

        foreach (var (path, content) in files)
            await env.ClientA.WriteTextAsync(path, content);

        await env.SyncBothAsync();

        foreach (var (path, content) in files)
        {
            Assert.True(env.ClientB.FileExists(path), $"Missing '{path}' on ClientB");
            Assert.Equal(content, await env.ClientB.ReadTextAsync(path));
        }

        await env.AssertConvergedAsync(checkServerMatches: true, checkEmptyDirectories: true);
    }

    /// <summary>
    /// 6. Empty folders:
    /// Create empty directories (and nested empty directories) on A ->
    /// verify empty folders sync to B and survive subsequent syncs without errors.
    /// </summary>
    [Fact]
    public async Task T06_EmptyFolders_SyncToClientBAndSurviveSubsequentSyncs()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        env.ClientA.CreateDirectory("empty-top");
        env.ClientA.CreateDirectory("parent/empty-child/empty-grandchild");

        await env.SyncBothAsync();
        // Run an extra sync round to ensure empty folders are not deleted or errored
        await env.SyncBothAsync();

        Assert.True(env.ClientB.DirectoryExists("empty-top"), "empty-top should exist on ClientB");
        Assert.True(env.ClientB.DirectoryExists("parent/empty-child/empty-grandchild"), "nested empty dir should exist on ClientB");
        await env.AssertConvergedAsync(checkServerMatches: true, checkEmptyDirectories: true);
    }

    /// <summary>
    /// 7. File rename and move:
    /// Rename a file in place, and move a file across folders on A ->
    /// old path removed and new path appears with intact content on B.
    /// </summary>
    [Fact]
    public async Task T07_FileRenameAndMove_PropagatesCleanlyToClientB()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("original.txt", "Rename me");
        await env.ClientA.WriteTextAsync("folder1/movable.txt", "Move me across folders");
        await env.SyncBothAsync();
        await env.AssertConvergedAsync();

        // Rename in place and move across folders
        env.ClientA.MoveFile("original.txt", "renamed.txt");
        env.ClientA.MoveFile("folder1/movable.txt", "folder2/sub/moved.txt");
        await env.SyncBothAsync();

        Assert.False(env.ClientB.FileExists("original.txt"));
        Assert.True(env.ClientB.FileExists("renamed.txt"));
        Assert.Equal("Rename me", await env.ClientB.ReadTextAsync("renamed.txt"));

        Assert.False(env.ClientB.FileExists("folder1/movable.txt"));
        Assert.True(env.ClientB.FileExists("folder2/sub/moved.txt"));
        Assert.Equal("Move me across folders", await env.ClientB.ReadTextAsync("folder2/sub/moved.txt"));

        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 8. Idempotent / no-op consecutive syncs:
    /// Run 3 back-to-back syncs on A and B with no changes ->
    /// 0 uploads, 0 downloads, 0 conflicts, 0 errors.
    /// </summary>
    [Fact]
    public async Task T08_IdempotentConsecutiveSyncs_ZeroUploadsDownloadsConflictsOrErrors()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("stable.txt", "Do not churn");
        await env.SyncBothAsync();

        env.ClientA.Faults.ClearRequestLog();
        env.ClientB.Faults.ClearRequestLog();

        for (int i = 0; i < 3; i++)
        {
            var rA = await env.ClientA.SyncAsync();
            var rB = await env.ClientB.SyncAsync();

            Assert.True(rA.Success, rA.ErrorMessage);
            Assert.True(rB.Success, rB.ErrorMessage);
            Assert.Equal(0, rA.ConflictsResolved);
            Assert.Equal(0, rB.ConflictsResolved);
            Assert.Equal(0, rA.ErrorsCount);
            Assert.Equal(0, rB.ErrorsCount);
        }

        // Verify no file upload (PUT/POST to api/files) or content download (/content) occurred
        Assert.DoesNotContain(env.ClientA.Faults.RequestLog, r =>
            (r.Method == HttpMethod.Put || r.Method == HttpMethod.Post) && r.PathAndQuery.Contains("api/files"));
        Assert.DoesNotContain(env.ClientB.Faults.RequestLog, r =>
            r.Method == HttpMethod.Get && r.PathAndQuery.Contains("/content"));

        await env.AssertConvergedAsync(checkServerMatches: true);
    }
}
