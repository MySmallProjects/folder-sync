namespace FolderSyncEr.Server.Storage;

/// <summary>
/// Shared helpers for canonical, backend-agnostic blob keys (always forward-slash delimited).
/// </summary>
public static class BlobKeyHelper
{
    /// <summary>
    /// Sanitizes a username into a safe single path segment for use in blob keys across all backends.
    /// </summary>
    public static string SanitizeUserSegment(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return "unknown";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(username.Trim().Select(ch =>
            invalid.Contains(ch) || ch == '/' || ch == '\\' || ch == ':' ? '_' : ch).ToArray());

        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
        {
            return "user";
        }

        return sanitized;
    }

    /// <summary>
    /// Builds the canonical forward-slash blob key: <c>{user}/{prefix}/{fileId}/{version}.blob</c>.
    /// </summary>
    public static string BuildBlobKey(string username, string fileId, long version)
    {
        var userFolder = SanitizeUserSegment(username);
        var prefix = fileId.Length >= 2 ? fileId[..2] : "00";
        return $"{userFolder}/{prefix}/{fileId}/{version}.blob";
    }

    /// <summary>
    /// Normalizes a stored blob key (which may contain backslashes from legacy Windows records)
    /// into forward-slash canonical form, rejecting directory traversal segments.
    /// </summary>
    public static string NormalizeKey(string blobKey)
    {
        if (string.IsNullOrWhiteSpace(blobKey))
        {
            throw new ArgumentException("Blob key must not be empty.", nameof(blobKey));
        }

        var normalized = blobKey.Replace('\\', '/').Trim('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException("Blob key must not be empty.", nameof(blobKey));
        }

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException($"Blob key contains an invalid path traversal segment: '{blobKey}'.", nameof(blobKey));
            }
        }

        return string.Join('/', segments);
    }
}
