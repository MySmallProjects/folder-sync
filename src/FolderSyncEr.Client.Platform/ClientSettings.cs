using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FolderSyncEr.Client.Platform;

public class AccountConfig
{
    public const string DefaultLegacyAccountId = "default";

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public string ServerUrl { get; set; } = "http://localhost:5000";
    public bool AllowUntrustedCertificates { get; set; } = false;
    public string? SyncFolderPath { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsPaused { get; set; } = false;

    public string GetDisplayLabel()
    {
        if (!string.IsNullOrWhiteSpace(Name))
        {
            return Name.Trim();
        }

        if (Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri))
        {
            return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        }

        return string.IsNullOrWhiteSpace(ServerUrl) ? $"Account {Id}" : ServerUrl.Trim();
    }

    public string GetLogSlug()
    {
        var baseName = GetDisplayLabel();
        var sb = new StringBuilder();
        foreach (var ch in baseName)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (ch == '.' || ch == ':' || ch == ' ' || ch == '/')
            {
                sb.Append('-');
            }
        }

        var slug = sb.ToString().Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "account";
        }

        var safeId = string.IsNullOrWhiteSpace(Id) ? DefaultLegacyAccountId : Id;
        var shortId = safeId.Length > 8 ? safeId[..8] : safeId;
        return $"{slug}-{shortId}";
    }
}

public static class AccountPathValidator
{
    public static bool HasOverlap(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
        {
            return false;
        }

        try
        {
            var normA = NormalizeDirectoryPath(pathA);
            var normB = NormalizeDirectoryPath(pathB);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (string.Equals(normA, normB, comparison))
            {
                return true;
            }

            return normA.StartsWith(normB + Path.DirectorySeparatorChar, comparison)
                || normB.StartsWith(normA + Path.DirectorySeparatorChar, comparison);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        if (!string.Equals(full, root, StringComparison.Ordinal))
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return full;
    }
}

public class ClientSettings
{
    public string ServerUrl { get; set; } = "http://localhost:5000";
    public bool AllowUntrustedCertificates { get; set; } = false;
    public string? SyncFolderPath { get; set; }
    public string ConflictPolicy { get; set; } = "KeepBoth";
    public int SyncIntervalSeconds { get; set; } = 60;
    public int UpdateCooldownSeconds { get; set; } = 30;
    public int MaxWaitSeconds { get; set; } = 300;
    public bool CloseToTray { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool StartOnSystemStartup { get; set; } = false;
    public bool ShowExplorerTab { get; set; } = true;
    public bool ShowDeletedTab { get; set; } = true;
    public bool ShowServerLogsTab { get; set; } = true;
    public bool ShowNotesTab { get; set; } = true;
    public List<AccountConfig> Accounts { get; set; } = new();
    public string? SelectedAccountId { get; set; }
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Ensures the Accounts collection is populated (migrating legacy single-account properties if needed)
    /// and that SelectedAccountId points to a valid account.
    /// </summary>
    public bool EnsureAccountsMigrated()
    {
        var changed = false;

        if (Accounts == null)
        {
            Accounts = new List<AccountConfig>();
            changed = true;
        }

        if (Accounts.Count == 0)
        {
            Accounts.Add(new AccountConfig
            {
                Id = AccountConfig.DefaultLegacyAccountId,
                Name = string.Empty,
                ServerUrl = string.IsNullOrWhiteSpace(ServerUrl) ? "http://localhost:5000" : ServerUrl.Trim().TrimEnd('/'),
                AllowUntrustedCertificates = AllowUntrustedCertificates,
                SyncFolderPath = SyncFolderPath,
                IsEnabled = true,
                IsPaused = false
            });
            changed = true;
        }

        foreach (var account in Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Id))
            {
                account.Id = Guid.NewGuid().ToString("N")[..12];
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(SelectedAccountId) ||
            !Accounts.Any(a => string.Equals(a.Id, SelectedAccountId, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedAccountId = Accounts[0].Id;
            changed = true;
        }

        return changed;
    }
}
