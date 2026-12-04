using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.TrashAndRestore)]
public sealed class SnapshotEndToEndTests
{
    /// <summary>
    /// 37. Hierarchical folder snapshot restore propagation:
    /// Create a nested top-level folder on Client A, sync to B, create S1,
    /// edit/add/delete files and create S2, sync to B, restore S1 ->
    /// next sync converges both Client A and Client B to exact S1 state with zero conflicts and S2 deleted.
    /// </summary>
    [Fact]
    public async Task T37_FolderSnapshotRestore_PropagatesExactSnapshotStateToBothClients()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("ProjectX/keep.txt", "Keep content");
        await env.ClientA.WriteTextAsync("ProjectX/sub/edit.txt", "Original v1");
        await env.ClientA.WriteTextAsync("ProjectX/remove_later.txt", "Original to restore");
        await env.SyncBothAsync();
        await env.AssertConvergedAsync(checkServerMatches: true);

        // Take Snapshot S1
        var s1Res = await env.ClientA.Api.CreateSnapshotAsync("ProjectX", "S1 Baseline");
        Assert.True(s1Res.IsSuccess, s1Res.ErrorMessage);
        var s1 = s1Res.Value!;

        // Mutate ProjectX on Client A and sync to Client B
        await env.ClientA.WriteTextAsync("ProjectX/sub/edit.txt", "Modified v2");
        await env.ClientA.WriteTextAsync("ProjectX/brand_new.txt", "Added after S1");
        env.ClientA.DeleteFile("ProjectX/remove_later.txt");
        await env.SyncBothAsync();
        await env.AssertConvergedAsync(checkServerMatches: true);

        // Take Snapshot S2
        var s2Res = await env.ClientA.Api.CreateSnapshotAsync("ProjectX", "S2 After Edits");
        Assert.True(s2Res.IsSuccess, s2Res.ErrorMessage);

        // Restore S1 (destructive linear rollback deletes S2)
        var restoreRes = await env.ClientA.Api.RestoreSnapshotAsync(s1.Id);
        Assert.True(restoreRes.IsSuccess, restoreRes.ErrorMessage);
        Assert.Equal(1, restoreRes.Value!.DeletedSnapshotsCount);

        // Sync both clients — both must converge to exact S1 state
        await env.SyncBothAsync();

        Assert.Equal("Keep content", await env.ClientA.ReadTextAsync("ProjectX/keep.txt"));
        Assert.Equal("Original v1", await env.ClientA.ReadTextAsync("ProjectX/sub/edit.txt"));
        Assert.Equal("Original to restore", await env.ClientA.ReadTextAsync("ProjectX/remove_later.txt"));
        Assert.False(env.ClientA.FileExists("ProjectX/brand_new.txt"));

        Assert.Equal("Keep content", await env.ClientB.ReadTextAsync("ProjectX/keep.txt"));
        Assert.Equal("Original v1", await env.ClientB.ReadTextAsync("ProjectX/sub/edit.txt"));
        Assert.Equal("Original to restore", await env.ClientB.ReadTextAsync("ProjectX/remove_later.txt"));
        Assert.False(env.ClientB.FileExists("ProjectX/brand_new.txt"));

        await env.AssertConvergedAsync(checkServerMatches: true);

        var remainingSnaps = await env.ClientA.Api.ListFolderSnapshotsAsync("ProjectX");
        Assert.Single(remainingSnaps);
        Assert.Equal(s1.Id, remainingSnaps[0].Id);
    }
}
