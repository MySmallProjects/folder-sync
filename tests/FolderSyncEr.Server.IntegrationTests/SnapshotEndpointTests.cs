using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using FolderSyncEr.Contracts;

namespace FolderSyncEr.Server.IntegrationTests;

public class SnapshotEndpointTests : IClassFixture<TestServerFixture>
{
    private readonly TestServerFixture _fixture;

    public SnapshotEndpointTests(TestServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task CreateListRenameDeleteAndZipExport_WorksEndToEnd()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-snap-1");
        var folder = $"SnapProj_{Guid.NewGuid():N}";

        await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest(folder));
        await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest($"{folder}/empty_sub"));
        await UploadFileAsync(client, $"{folder}/readme.txt", "Hello Snapshot v1");
        await UploadFileAsync(client, $"{folder}/sub/notes.txt", "Nested file content");

        // Create snapshot
        var createRes = await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folder, "Initial Baseline"));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var snap = (await createRes.Content.ReadFromJsonAsync<SnapshotDto>())!;
        Assert.Equal("Initial Baseline", snap.Name);
        Assert.Equal(1, snap.SequenceNumber);
        Assert.Equal(2, snap.FileCount);
        Assert.True(snap.DirectoryCount >= 1);

        // List folders includes badge count
        var folders = await client.GetFromJsonAsync<List<SnapshotFolderDto>>(ApiRoutes.SnapshotFolders);
        var folderSummary = Assert.Single(folders!, f => f.FolderPath == folder);
        Assert.Equal(1, folderSummary.SnapshotCount);
        Assert.False(folderSummary.IsFolderDeleted);

        // Rename snapshot
        var renameRes = await client.PatchAsJsonAsync($"{ApiRoutes.Snapshots}/{snap.Id}", new RenameSnapshotRequest("Before Refactor"));
        Assert.Equal(HttpStatusCode.OK, renameRes.StatusCode);
        var renamed = (await renameRes.Content.ReadFromJsonAsync<SnapshotDto>())!;
        Assert.Equal("Before Refactor", renamed.Name);

        // Download snapshot as ZIP and verify contents
        var zipRes = await client.GetAsync($"{ApiRoutes.Snapshots}/{snap.Id}/export");
        Assert.Equal(HttpStatusCode.OK, zipRes.StatusCode);
        await using var zipStream = await zipRes.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var readmeEntry = archive.GetEntry("readme.txt");
        Assert.NotNull(readmeEntry);
        using (var sr = new StreamReader(readmeEntry!.Open()))
        {
            Assert.Equal("Hello Snapshot v1", await sr.ReadToEndAsync());
        }
        Assert.NotNull(archive.GetEntry("sub/notes.txt"));
        Assert.NotNull(archive.GetEntry("empty_sub/"));

        // Delete snapshot
        var delRes = await client.DeleteAsync($"{ApiRoutes.Snapshots}/{snap.Id}");
        Assert.Equal(HttpStatusCode.OK, delRes.StatusCode);
        var delBody = (await delRes.Content.ReadFromJsonAsync<DeleteSnapshotsResultDto>())!;
        Assert.Equal(1, delBody.DeletedCount);

        var remaining = await client.GetFromJsonAsync<List<SnapshotDto>>($"{ApiRoutes.Snapshots}?folder={Uri.EscapeDataString(folder)}");
        Assert.Empty(remaining!);
    }

    [Fact]
    public async Task CreateSnapshot_OnNestedSubfolder_ReturnsBadRequest()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-snap-nested");
        var folder = $"SnapParent_{Guid.NewGuid():N}";
        await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest($"{folder}/child"));

        var res = await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest($"{folder}/child", "Nested Not Allowed"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task DestructiveLinearRestore_RevertsModifiedRestoresDeletedRemovesNewer_AndDeletesNewerSnapshots()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-snap-restore");
        var folder = $"SnapRestore_{Guid.NewGuid():N}";

        await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest(folder));
        var fKeep = await UploadFileAsync(client, $"{folder}/keep.txt", "unchanged");
        var fEdit = await UploadFileAsync(client, $"{folder}/edit.txt", "version-1");
        var fDel = await UploadFileAsync(client, $"{folder}/deleted.txt", "bring-me-back");

        // S1
        var s1 = (await (await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folder, "S1")))
            .Content.ReadFromJsonAsync<SnapshotDto>())!;

        // Mutate folder after S1
        await UploadFileAsync(client, $"{folder}/edit.txt", "version-2-modified");
        await client.DeleteAsync($"api/files/{fDel.Id}");
        var fNew = await UploadFileAsync(client, $"{folder}/added_later.txt", "should-be-removed");

        // S2 and S3
        var s2 = (await (await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folder, "S2")))
            .Content.ReadFromJsonAsync<SnapshotDto>())!;
        await UploadFileAsync(client, $"{folder}/edit.txt", "version-3-latest");
        var s3 = (await (await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folder, "S3")))
            .Content.ReadFromJsonAsync<SnapshotDto>())!;

        // Preview restore of S1
        var preview = await client.GetFromJsonAsync<SnapshotRestorePreviewDto>($"{ApiRoutes.Snapshots}/{s1.Id}/restore-preview");
        Assert.NotNull(preview);
        Assert.Equal(new[] { "S2", "S3" }, preview!.SnapshotsToDelete);
        Assert.Equal(1, preview.FilesToOverwrite);
        Assert.Equal(1, preview.FilesToRestore);
        Assert.Equal(1, preview.FilesToRemove);

        // Execute restore of S1
        var restoreRes = await client.PostAsync($"{ApiRoutes.Snapshots}/{s1.Id}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restoreRes.StatusCode);
        var restoreResult = (await restoreRes.Content.ReadFromJsonAsync<SnapshotRestoreResultDto>())!;
        Assert.Equal(2, restoreResult.FilesRestored); // edit.txt + deleted.txt (keep.txt was skipped as identical!)
        Assert.Equal(1, restoreResult.FilesRemoved);  // added_later.txt
        Assert.Equal(2, restoreResult.DeletedSnapshotsCount); // S2 + S3

        // Verify only S1 remains
        var snapsAfter = await client.GetFromJsonAsync<List<SnapshotDto>>($"{ApiRoutes.Snapshots}?folder={Uri.EscapeDataString(folder)}");
        Assert.Single(snapsAfter!);
        Assert.Equal(s1.Id, snapsAfter![0].Id);

        // Verify file states
        var editMeta = await client.GetFromJsonAsync<FileDto>($"api/files/meta?path={Uri.EscapeDataString($"{folder}/edit.txt")}");
        Assert.False(editMeta!.IsDeleted);
        var editContent = await client.GetStringAsync($"api/files/{editMeta.Id}/content");
        Assert.Equal("version-1", editContent);

        var delMeta = await client.GetFromJsonAsync<FileDto>($"api/files/meta?path={Uri.EscapeDataString($"{folder}/deleted.txt")}");
        Assert.False(delMeta!.IsDeleted);
        var delContent = await client.GetStringAsync($"api/files/{delMeta.Id}/content");
        Assert.Equal("bring-me-back", delContent);

        var addedMeta = await client.GetFromJsonAsync<FileDto>($"api/files/meta?path={Uri.EscapeDataString($"{folder}/added_later.txt")}");
        Assert.True(addedMeta!.IsDeleted);
    }

    [Fact]
    public async Task BlobPinning_ProtectsSnapshotFromVersionPruningAndTrashPurge_AndGCsOnSnapshotDelete()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-snap-pin");
        var folder = $"SnapPin_{Guid.NewGuid():N}";
        await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest(folder));

        var file = await UploadFileAsync(client, $"{folder}/pinned.txt", "original-pinned-content-1234567890");
        var snap = (await (await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folder, "Pinned")))
            .Content.ReadFromJsonAsync<SnapshotDto>())!;

        // Upload 7 more versions (exceeding VersionRetentionCount=5)
        for (int i = 2; i <= 8; i++)
        {
            await UploadFileAsync(client, $"{folder}/pinned.txt", $"newer-version-{i}");
        }

        // Soft-delete and permanently purge from Trash
        await client.DeleteAsync($"api/files/{file.Id}");
        var purgeRes = await client.DeleteAsync($"{ApiRoutes.Trash}/{file.Id}");
        Assert.Equal(HttpStatusCode.OK, purgeRes.StatusCode);

        // Snapshot ZIP export must still contain the original pinned content!
        var zipRes = await client.GetAsync($"{ApiRoutes.Snapshots}/{snap.Id}/export");
        Assert.Equal(HttpStatusCode.OK, zipRes.StatusCode);
        await using (var zs = await zipRes.Content.ReadAsStreamAsync())
        using (var archive = new ZipArchive(zs, ZipArchiveMode.Read))
        using (var sr = new StreamReader(archive.GetEntry("pinned.txt")!.Open()))
        {
            Assert.Equal("original-pinned-content-1234567890", await sr.ReadToEndAsync());
        }

        // Restoring the snapshot brings back the permanently purged file intact
        var restoreRes = await client.PostAsync($"{ApiRoutes.Snapshots}/{snap.Id}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restoreRes.StatusCode);
        var restoredMeta = await client.GetFromJsonAsync<FileDto>($"api/files/meta?path={Uri.EscapeDataString($"{folder}/pinned.txt")}");
        Assert.NotNull(restoredMeta);
        Assert.False(restoredMeta!.IsDeleted);
        Assert.Equal("original-pinned-content-1234567890", await client.GetStringAsync($"api/files/{restoredMeta.Id}/content"));

        // Delete all snapshots
        var delAllRes = await client.DeleteAsync($"{ApiRoutes.Snapshots}?folder={Uri.EscapeDataString(folder)}");
        Assert.Equal(HttpStatusCode.OK, delAllRes.StatusCode);
    }

    [Fact]
    public async Task RenameTopLevelFolder_SnapshotsFollowNewName_AndDeletePreservesSnapshots()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-snap-rename");
        var folderA = $"SnapOrig_{Guid.NewGuid():N}";
        var folderB = $"SnapRenamed_{Guid.NewGuid():N}";

        var dir = (await (await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest(folderA)))
            .Content.ReadFromJsonAsync<FileDto>())!;
        await UploadFileAsync(client, $"{folderA}/doc.txt", "hello");

        await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folderA, "Before Rename"));

        // Rename top-level folder A -> B
        var moveRes = await client.PostAsJsonAsync(ApiRoutes.Move, new MoveFileRequest(folderA, folderB, null));
        Assert.Equal(HttpStatusCode.OK, moveRes.StatusCode);

        // Snapshots now appear under folderB
        var snapsB = await client.GetFromJsonAsync<List<SnapshotDto>>($"{ApiRoutes.Snapshots}?folder={Uri.EscapeDataString(folderB)}");
        Assert.Single(snapsB!);
        Assert.Equal("Before Rename", snapsB![0].Name);

        // Soft-delete folderB
        await client.DeleteAsync($"api/files/{dir.Id}");

        // Folder still appears in snapshot folders list, marked IsFolderDeleted = true
        var folders = await client.GetFromJsonAsync<List<SnapshotFolderDto>>(ApiRoutes.SnapshotFolders);
        var deletedEntry = Assert.Single(folders!, f => f.FolderPath == folderB);
        Assert.True(deletedEntry.IsFolderDeleted);
        Assert.Equal(1, deletedEntry.SnapshotCount);
    }

    [Fact]
    public async Task UserQuotaAndStorageBreakdown_TracksActiveAndSnapshotUsageSeparately()
    {
        var (client, login) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-snap-quota");
        var folder = $"SnapQuota_{Guid.NewGuid():N}";
        await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest(folder));

        // Set custom quota on this admin user via PUT /api/users/{id}/quota
        long customQuota = 500L * 1024 * 1024;
        var quotaRes = await client.PutAsJsonAsync($"api/users/{login.User.Id}/quota", new UpdateUserQuotaRequest(customQuota));
        Assert.Equal(HttpStatusCode.OK, quotaRes.StatusCode);
        var updatedUser = (await quotaRes.Content.ReadFromJsonAsync<AdminUserDto>())!;
        Assert.Equal(customQuota, updatedUser.QuotaBytes);
        Assert.Equal(customQuota, updatedUser.EffectiveQuotaBytes);

        // Upload a 1000-byte file and snapshot it, then overwrite with a 2000-byte file
        await UploadFileAsync(client, $"{folder}/data.bin", new string('A', 1000));
        await client.PostAsJsonAsync(ApiRoutes.Snapshots, new CreateSnapshotRequest(folder, "S1"));
        await UploadFileAsync(client, $"{folder}/data.bin", new string('B', 2000));

        // GET /api/storage should reflect quota + non-zero ActiveUsedSpace and SnapshotsUsedSpace >= 1000
        var storage = await client.GetFromJsonAsync<StorageInfoDto>(ApiRoutes.Storage);
        Assert.NotNull(storage);
        Assert.Equal(customQuota, storage!.Quota);
        Assert.True(storage.ActiveUsedSpace >= 2000);
        Assert.True(storage.SnapshotsUsedSpace >= 1000);

        // GET /api/users/{id}/storage returns the same breakdown
        var details = await client.GetFromJsonAsync<UserStorageDetailsDto>($"api/users/{login.User.Id}/storage");
        Assert.NotNull(details);
        Assert.Equal(customQuota, details!.EffectiveQuotaBytes);
        Assert.Equal(storage.ActiveUsedSpace, details.ActiveUsedSpace);
        Assert.Equal(storage.SnapshotsUsedSpace, details.SnapshotsUsedSpace);

        // Clear quota back to null
        var clearRes = await client.PutAsJsonAsync($"api/users/{login.User.Id}/quota", new UpdateUserQuotaRequest(null));
        Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);
    }

    private static async Task<FileDto> UploadFileAsync(HttpClient client, string path, string content)
    {
        using var reqContent = new StringContent(content, Encoding.UTF8, "application/octet-stream");
        var res = await client.PutAsync($"{ApiRoutes.Files}?path={Uri.EscapeDataString(path)}", reqContent);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<FileDto>())!;
    }
}
