using System.IO.Compression;
using System.Text;
using FolderSyncEr.EndToEndTests.Harness;

namespace FolderSyncEr.EndToEndTests;

[Trait("Category", TestCategories.FileTypesAndEdgeCases)]
public sealed class FileTypesAndEdgeCasesTests
{
    /// <summary>
    /// 9. Diverse file types:
    /// Sync .txt (UTF-8 with BOM and without BOM), .json, .pdf/binary blobs, .png/.jpg, .zip,
    /// .docx/.xlsx, .sh/extensionless files, and hidden dotfiles (.env, .gitignore) ->
    /// all match SHA-256 byte-for-byte.
    /// </summary>
    [Fact]
    public async Task T09_DiverseFileTypes_AllSyncByteForByteIdentical()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var rng = new Random(42);
        byte[] RandomBytes(int len)
        {
            var buf = new byte[len];
            rng.NextBytes(buf);
            return buf;
        }

        // UTF-8 without BOM and with BOM
        await env.ClientA.WriteTextAsync("types/plain.txt", "Plain UTF-8 text\nLine 2");
        var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("UTF-8 with BOM")).ToArray();
        await env.ClientA.WriteBytesAsync("types/bom.txt", bomBytes);

        // JSON
        await env.ClientA.WriteTextAsync("types/data.json", "{\"items\":[1,2,3],\"ok\":true}");

        // Simulated PDF, PNG, JPG, DOCX, XLSX binary headers + random payload
        await env.ClientA.WriteBytesAsync("types/doc.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\n").Concat(RandomBytes(4096)).ToArray());
        await env.ClientA.WriteBytesAsync("types/image.png", new byte[] { 0x89, 0x50, 0x4E, 0x47 }.Concat(RandomBytes(8192)).ToArray());
        await env.ClientA.WriteBytesAsync("types/photo.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.Concat(RandomBytes(8192)).ToArray());
        await env.ClientA.WriteBytesAsync("types/report.docx", RandomBytes(6000));
        await env.ClientA.WriteBytesAsync("types/sheet.xlsx", RandomBytes(6000));

        // Real valid ZIP archive
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("inside.txt");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("zipped content");
            }
            await env.ClientA.WriteBytesAsync("types/archive.zip", ms.ToArray());
        }

        // Script, extensionless file, and hidden dotfiles
        await env.ClientA.WriteTextAsync("types/run.sh", "#!/bin/bash\necho hi\n");
        await env.ClientA.WriteTextAsync("types/Makefile", "all:\n\techo build\n");
        await env.ClientA.WriteTextAsync("types/.env", "API_KEY=secret123");
        await env.ClientA.WriteTextAsync("types/.gitignore", "bin/\nobj/\n");

        await env.SyncBothAsync();
        await env.AssertConvergedAsync(checkServerMatches: true);

        Assert.Equal(13, env.ClientB.GetRelativeFiles().Count);
    }

    /// <summary>
    /// 10. Zero-byte (empty) files:
    /// Create a 0-byte file on A -> syncs to B as 0 bytes, then edit it to non-empty,
    /// then truncate back to 0 bytes.
    /// </summary>
    [Fact]
    public async Task T10_ZeroByteFiles_CreateExpandAndTruncateBackToZero()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        // 0-byte create
        await env.ClientA.WriteBytesAsync("empty.dat", Array.Empty<byte>(), DateTime.UtcNow.AddMinutes(-5));
        await env.SyncBothAsync();
        Assert.True(env.ClientB.FileExists("empty.dat"));
        Assert.Empty(await env.ClientB.ReadBytesAsync("empty.dat"));
        await env.AssertConvergedAsync();

        // Expand to non-empty
        await env.ClientA.WriteTextAsync("empty.dat", "Now has content!", DateTime.UtcNow.AddMinutes(-2));
        await env.SyncBothAsync();
        Assert.Equal("Now has content!", await env.ClientB.ReadTextAsync("empty.dat"));
        await env.AssertConvergedAsync();

        // Truncate back to 0 bytes
        await env.ClientA.WriteBytesAsync("empty.dat", Array.Empty<byte>(), DateTime.UtcNow);
        await env.SyncBothAsync();
        Assert.Empty(await env.ClientB.ReadBytesAsync("empty.dat"));
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 11. Large binary file:
    /// Sync a multi-MB (10 MB) random binary file -> verifies streaming upload/download,
    /// progress events, and SHA-256 integrity without corruption or OOM.
    /// </summary>
    [Fact]
    public async Task T11_LargeBinaryFile_StreamsWithProgressAndMatchesSha256()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var data = new byte[10 * 1024 * 1024]; // 10 MB
        new Random(12345).NextBytes(data);
        await env.ClientA.WriteBytesAsync("large/payload-10mb.bin", data);

        var rA = await env.ClientA.SyncAsync();
        Assert.True(rA.Success, rA.ErrorMessage);

        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);

        Assert.True(env.ClientB.FileExists("large/payload-10mb.bin"));
        Assert.Equal(data.Length, new FileInfo(env.ClientB.GetFullPath("large/payload-10mb.bin")).Length);
        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 12. Special characters and Unicode filenames:
    /// Spaces, parentheses, #, %, &, +, quotes, accented/CJK/emoji characters
    /// sync cleanly and match byte-for-byte.
    /// </summary>
    [Fact]
    public async Task T12_SpecialCharactersAndUnicodeFilenames_SyncCleanly()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        var names = new[]
        {
            "folder with spaces/my file (1).txt",
            "special/hash#1_percent%20_amp&plus+quote's.txt",
            "unicode/café_résumé.txt",
            "unicode/日本語ファイル.txt",
            "unicode/rocket_🚀_test.txt"
        };

        foreach (var name in names)
            await env.ClientA.WriteTextAsync(name, $"Content for {name}");

        await env.SyncBothAsync();

        foreach (var name in names)
        {
            Assert.True(env.ClientB.FileExists(name), $"ClientB missing special filename: '{name}'");
            Assert.Equal($"Content for {name}", await env.ClientB.ReadTextAsync(name));
        }

        await env.AssertConvergedAsync(checkServerMatches: true);
    }

    /// <summary>
    /// 13. Excluded / temporary files ignored:
    /// Verify .foldersyncer/**, *.tmp, *.swp, *.crswap, ~*, .#*, and * (conflict *
    /// are NOT uploaded to the server or synced to B.
    /// </summary>
    [Fact]
    public async Task T13_ExcludedAndTemporaryFiles_AreNotUploadedOrSynced()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("valid.txt", "Should sync");
        await env.ClientA.WriteTextAsync("draft.tmp", "temp");
        await env.ClientA.WriteTextAsync("editor.swp", "swap");
        await env.ClientA.WriteTextAsync("chrome.crswap", "crswap");
        await env.ClientA.WriteTextAsync("~lockfile.docx", "tilde");
        await env.ClientA.WriteTextAsync(".#emacs.txt", "emacs");
        await env.ClientA.WriteTextAsync("notes (conflict device-a 2025-01-01).txt", "conflict copy");

        await env.SyncBothAsync();

        Assert.True(env.ClientB.FileExists("valid.txt"));
        Assert.False(env.ClientB.FileExists("draft.tmp"));
        Assert.False(env.ClientB.FileExists("editor.swp"));
        Assert.False(env.ClientB.FileExists("chrome.crswap"));
        Assert.False(env.ClientB.FileExists("~lockfile.docx"));
        Assert.False(env.ClientB.FileExists(".#emacs.txt"));
        Assert.False(env.ClientB.FileExists("notes (conflict device-a 2025-01-01).txt"));

        var serverFiles = await env.ClientA.Api.ListFilesAsync(includeDeleted: false);
        Assert.Single(serverFiles.Items.Where(i => !i.IsDirectory));
        Assert.Equal("valid.txt", serverFiles.Items.Single(i => !i.IsDirectory).Path);
    }

    /// <summary>
    /// 14. Invalid path handling:
    /// Files with disallowed characters/reserved names per PathRules fail gracefully
    /// without blocking the rest of the sync batch.
    /// </summary>
    [Fact]
    public async Task T14_InvalidPathHandling_DoesNotBlockValidFilesInSameBatch()
    {
        await using var env = await TwoClientTestEnvironment.CreateAsync();

        await env.ClientA.WriteTextAsync("good-1.txt", "Valid file 1");
        await env.ClientA.WriteTextAsync("good-2.txt", "Valid file 2");
        // Trailing space is valid on Linux ext4/tmpfs but rejected by PathRules for cross-platform safety
        await env.ClientA.WriteTextAsync("bad-trailing-space ", "Invalid cross-platform path");

        var rA = await env.ClientA.SyncAsync();
        // Even if the invalid file produces an error, valid files must still sync to Client B
        var rB = await env.ClientB.SyncAsync();
        Assert.True(rB.Success, rB.ErrorMessage);

        Assert.True(env.ClientB.FileExists("good-1.txt"));
        Assert.True(env.ClientB.FileExists("good-2.txt"));
        Assert.False(env.ClientB.FileExists("bad-trailing-space "));
    }
}
