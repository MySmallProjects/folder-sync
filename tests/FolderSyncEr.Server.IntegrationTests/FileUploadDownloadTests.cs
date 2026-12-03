using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FolderSyncEr.Contracts;

namespace FolderSyncEr.Server.IntegrationTests;

public class FileUploadDownloadTests : IClassFixture<TestServerFixture>
{
    private readonly TestServerFixture _fixture;

    public FileUploadDownloadTests(TestServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task UploadFile_WithValidStreamAndSha256_ReturnsCreatedAndPersists()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-upload");

        var fileContent = "Hello, Cross-Device Sync Server!"u8.ToArray();
        var sha256Hex = Convert.ToHexString(SHA256.HashData(fileContent)).ToLowerInvariant();
        var filePath = "docs/welcome.txt";

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path={filePath}");
        request.Content = new ByteArrayContent(fileContent);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add(ApiHeaders.ContentSha256, sha256Hex);
        request.Headers.Add(ApiHeaders.LastModifiedUtc, DateTime.UtcNow.ToString("o"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var fileDto = await response.Content.ReadFromJsonAsync<FileDto>();
        Assert.NotNull(fileDto);
        Assert.Equal(filePath, fileDto.Path);
        Assert.Equal(sha256Hex, fileDto.Sha256);
        Assert.Equal(fileContent.Length, fileDto.Size);
        Assert.Equal(1, fileDto.Version);

        // Verify ETag on response
        Assert.True(response.Headers.Contains(ApiHeaders.ETag));
    }

    [Fact]
    public async Task UploadFile_WithMismatchSha256_Returns422UnprocessableEntity()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-hash-err");

        var fileContent = "Content A"u8.ToArray();
        var wrongSha256 = "0000000000000000000000000000000000000000000000000000000000000000";

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path=test/wronghash.txt");
        request.Content = new ByteArrayContent(fileContent);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add(ApiHeaders.ContentSha256, wrongSha256);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task UploadFile_WithPathTraversal_Returns400BadRequest()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync();

        var fileContent = "Malicious"u8.ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path=../../etc/passwd");
        request.Content = new ByteArrayContent(fileContent);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DownloadFile_ReturnsExactBytesAndEtag()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-download");

        var fileContent = Encoding.UTF8.GetBytes("Download test payload with special characters: 🚀 12345");
        var sha256Hex = Convert.ToHexString(SHA256.HashData(fileContent)).ToLowerInvariant();
        var filePath = "reports/download_test.txt";

        // Upload first
        using var uploadReq = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path={filePath}");
        uploadReq.Content = new ByteArrayContent(fileContent);
        uploadReq.Headers.Add(ApiHeaders.ContentSha256, sha256Hex);
        var uploadRes = await client.SendAsync(uploadReq);
        Assert.Equal(HttpStatusCode.Created, uploadRes.StatusCode);
        var fileDto = await uploadRes.Content.ReadFromJsonAsync<FileDto>();
        Assert.NotNull(fileDto);

        // Download by ID
        var downloadRes = await client.GetAsync($"api/files/{fileDto.Id}/content");
        Assert.Equal(HttpStatusCode.OK, downloadRes.StatusCode);
        var downloadedBytes = await downloadRes.Content.ReadAsByteArrayAsync();

        Assert.Equal(fileContent, downloadedBytes);
        Assert.Equal($"\"{sha256Hex}\"", downloadRes.Headers.ETag?.Tag);
    }

    [Fact]
    public async Task DownloadFile_WithRangeHeader_Returns206PartialContent()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-range");

        var fullString = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var fileContent = Encoding.UTF8.GetBytes(fullString);
        var sha256Hex = Convert.ToHexString(SHA256.HashData(fileContent)).ToLowerInvariant();
        var filePath = "data/range_test.txt";

        // Upload
        using var uploadReq = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path={filePath}");
        uploadReq.Content = new ByteArrayContent(fileContent);
        uploadReq.Headers.Add(ApiHeaders.ContentSha256, sha256Hex);
        var uploadRes = await client.SendAsync(uploadReq);
        var fileDto = await uploadRes.Content.ReadFromJsonAsync<FileDto>();
        Assert.NotNull(fileDto);

        // Download range 5-9 (5 bytes: '56789')
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"api/files/{fileDto.Id}/content");
        rangeReq.Headers.Range = new RangeHeaderValue(5, 9);
        var rangeRes = await client.SendAsync(rangeReq);

        Assert.Equal(HttpStatusCode.PartialContent, rangeRes.StatusCode);
        var rangeBytes = await rangeRes.Content.ReadAsByteArrayAsync();
        Assert.Equal("56789", Encoding.UTF8.GetString(rangeBytes));
    }

    [Fact]
    public async Task FileVersions_ListAndDownloadSpecificVersion_ReturnsExactBytesForEachVersion()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-versions");
        var filePath = "docs/notes.txt";

        var v1Bytes = Encoding.UTF8.GetBytes("Version 1 content");
        var v2Bytes = Encoding.UTF8.GetBytes("Version 2 updated content");
        var v3Bytes = Encoding.UTF8.GetBytes("Version 3 final content");

        FileDto? latestDto = null;
        foreach (var payload in new[] { v1Bytes, v2Bytes, v3Bytes })
        {
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path={filePath}");
            req.Content = new ByteArrayContent(payload);
            req.Headers.Add(ApiHeaders.ContentSha256, sha);
            var res = await client.SendAsync(req);
            Assert.True(res.IsSuccessStatusCode);
            latestDto = await res.Content.ReadFromJsonAsync<FileDto>();
        }

        Assert.NotNull(latestDto);
        Assert.Equal(3, latestDto.Version);

        // List versions
        var listRes = await client.GetAsync($"api/files/{latestDto.Id}/versions");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var versions = await listRes.Content.ReadFromJsonAsync<List<FileVersionDto>>();
        Assert.NotNull(versions);
        Assert.Equal(3, versions.Count);
        Assert.Equal(new long[] { 3L, 2L, 1L }, versions.Select(v => v.Version).ToArray());
        Assert.True(versions[0].IsCurrent);
        Assert.False(versions[1].IsCurrent);
        Assert.False(versions[2].IsCurrent);

        // Download v1
        var v1Res = await client.GetAsync($"api/files/{latestDto.Id}/versions/1/content");
        Assert.Equal(HttpStatusCode.OK, v1Res.StatusCode);
        Assert.Equal(v1Bytes, await v1Res.Content.ReadAsByteArrayAsync());
        Assert.Equal("notes.v1.txt", v1Res.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        // Download v2
        var v2Res = await client.GetAsync($"api/files/{latestDto.Id}/versions/2/content");
        Assert.Equal(HttpStatusCode.OK, v2Res.StatusCode);
        Assert.Equal(v2Bytes, await v2Res.Content.ReadAsByteArrayAsync());
        Assert.Equal("notes.v2.txt", v2Res.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        // Download v3 (current)
        var v3Res = await client.GetAsync($"api/files/{latestDto.Id}/versions/3/content");
        Assert.Equal(HttpStatusCode.OK, v3Res.StatusCode);
        Assert.Equal(v3Bytes, await v3Res.Content.ReadAsByteArrayAsync());
        Assert.Equal("notes.txt", v3Res.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        // Nonexistent version returns 404
        var missingRes = await client.GetAsync($"api/files/{latestDto.Id}/versions/99/content");
        Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);
    }

    [Fact]
    public async Task DownloadDirectoryZip_ReturnsOnlyFolderContentsWithRelativePaths()
    {
        var (client, _) = await _fixture.CreateAuthenticatedClientAsync(deviceId: "dev-zip");

        async Task<FileDto> UploadAsync(string path, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{ApiRoutes.Files}?path={Uri.EscapeDataString(path)}");
            req.Content = new ByteArrayContent(bytes);
            req.Headers.Add(ApiHeaders.ContentSha256, sha);
            var res = await client.SendAsync(req);
            Assert.True(res.IsSuccessStatusCode);
            return (await res.Content.ReadFromJsonAsync<FileDto>())!;
        }

        await UploadAsync("projects/alpha/readme.md", "Alpha readme v1");
        await UploadAsync("projects/alpha/readme.md", "Alpha readme v2");
        await UploadAsync("projects/alpha/sub/data.json", "{\"ok\":true}");
        var deletedFile = await UploadAsync("projects/alpha/removed.txt", "should not be in zip");
        await UploadAsync("projects/beta/other.txt", "Beta file");

        // Create an empty subdirectory inside projects/alpha
        var mkdirRes = await client.PostAsJsonAsync(ApiRoutes.Directories, new CreateDirectoryRequest("projects/alpha/empty-dir"));
        Assert.Equal(HttpStatusCode.OK, mkdirRes.StatusCode);

        // Soft-delete removed.txt
        var delRes = await client.DeleteAsync($"api/files/{deletedFile.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);

        // Download folder zip for projects/alpha
        var zipRes = await client.GetAsync($"{ApiRoutes.DirectoryDownload}?path={Uri.EscapeDataString("projects/alpha")}");
        Assert.Equal(HttpStatusCode.OK, zipRes.StatusCode);
        Assert.Equal("application/zip", zipRes.Content.Headers.ContentType?.MediaType);
        Assert.Equal("alpha.zip", zipRes.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        await using var zipStream = await zipRes.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        var entryNames = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
        Assert.Contains("readme.md", entryNames);
        Assert.Contains("sub/data.json", entryNames);
        Assert.Contains("empty-dir/", entryNames);
        Assert.DoesNotContain("removed.txt", entryNames);
        Assert.DoesNotContain(entryNames, n => n.Contains("other.txt"));

        using var readmeReader = new StreamReader(archive.GetEntry("readme.md")!.Open());
        Assert.Equal("Alpha readme v2", await readmeReader.ReadToEndAsync());

        // Nonexistent folder returns 404
        var missingRes = await client.GetAsync($"{ApiRoutes.DirectoryDownload}?path={Uri.EscapeDataString("projects/does-not-exist")}");
        Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);

        // Requesting a file path as a directory returns 404
        var fileAsDirRes = await client.GetAsync($"{ApiRoutes.DirectoryDownload}?path={Uri.EscapeDataString("projects/beta/other.txt")}");
        Assert.Equal(HttpStatusCode.NotFound, fileAsDirRes.StatusCode);
    }
}

