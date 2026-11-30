using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.TrashAndRestore)]
public sealed class TrashAndRestoreTests
{
    /// <summary>
    /// 34. Local trash retention:
    /// When B deletes a file because A deleted it, verify B's old copy is preserved
    /// in B/.foldersyncer/trash/ with intact original content.
    /// </summary>
    [Fact]
    public async Task T34_LocalTrashRetention_DeletedFilePreservedInClientBTrashFolder()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("precious/data.txt", "Recoverable payload");
        await env.SyncBothAsync();
        Assert.True(env.ClientB.FileExists("precious/data.txt"));

        // Client A deletes the file -> Client B should move its local copy to .foldersyncer/trash/
        env.ClientA.DeleteFile("precious/data.txt");
        await env.SyncBothAsync();

        Assert.False(env.ClientB.FileExists("precious/data.txt"));

        var trashFiles = env.ClientB.GetTrashFiles();
        var trashedEntry = Assert.Single(trashFiles, f => f.EndsWith("data.txt", StringComparison.OrdinalIgnoreCase));
        var trashedFullPath = Path.Combine(env.ClientB.SyncFolderPath, ".foldersyncer", "trash",
            trashedEntry.Replace('/', Path.DirectorySeparatorChar));
        Assert.Equal("Recoverable payload", await File.ReadAllTextAsync(trashedFullPath));
    }

    /// <summary>
    /// 35. Server trash restore propagation:
    /// Delete a file on A, sync A and B (file gone from both), restore the file via the server Trash API ->
    /// next sync downloads the restored file cleanly to BOTH A and B with intact SHA-256.
    /// </summary>
    [Fact]
    public async Task T35_ServerTrashRestore_PropagatesRestoredFileToBothClients()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("restorable.txt", "Bring me back from server trash!");
        await env.SyncBothAsync();
        var originalHash = env.ClientA.ComputeSha256Hex("restorable.txt");

        // Delete on A and propagate to B
        env.ClientA.DeleteFile("restorable.txt");
        await env.SyncBothAsync();
        Assert.False(env.ClientA.FileExists("restorable.txt"));
        Assert.False(env.ClientB.FileExists("restorable.txt"));

        // Restore via Server Trash API
        var deletedItems = await env.ClientA.Api.ListDeletedItemsAsync();
        var deleted = Assert.Single(deletedItems, d => d.Path == "restorable.txt");
        var restoreResult = await env.ClientA.Api.RestoreDeletedItemAsync(deleted.Id);
        Assert.True(restoreResult.IsSuccess, restoreResult.ErrorMessage);

        // Next sync on both clients must download the restored file cleanly
        await env.SyncBothAsync();

        Assert.True(env.ClientA.FileExists("restorable.txt"), "Restored file missing on ClientA");
        Assert.True(env.ClientB.FileExists("restorable.txt"), "Restored file missing on ClientB");
        Assert.Equal(originalHash, env.ClientA.ComputeSha256Hex("restorable.txt"));
        Assert.Equal(originalHash, env.ClientB.ComputeSha256Hex("restorable.txt"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }
}
