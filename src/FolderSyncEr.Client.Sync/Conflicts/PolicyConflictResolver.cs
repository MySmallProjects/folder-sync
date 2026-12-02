using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FolderSyncEr.Client.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oire.SharpSync.Core;

namespace FolderSyncEr.Client.Sync.Conflicts;

/// <summary>
/// Pluggable conflict resolver adhering to the user-selected ConflictPolicy.
/// Handles:
/// - KeepBoth: clones local loser to 'name (conflict <device> <timestamp>).ext' then UseRemote.
/// - NewestWins: compares LastModified UTC timestamps.
/// - Prompt: requests interactive user decision via IConflictPromptHandler.
/// </summary>
public sealed class PolicyConflictResolver : IConflictResolver
{
    private readonly string _localRootPath;
    private readonly string _deviceId;
    private readonly IConflictPromptHandler? _promptHandler;
    private readonly ILogger<PolicyConflictResolver> _logger;

    public ConflictPolicy Policy { get; set; } = ConflictPolicy.KeepBoth;

    /// <summary>
    /// Raised after a conflict is evaluated and resolved, with full diagnostic and user guidance details.
    /// </summary>
    public event EventHandler<ConflictActivityDetails>? ConflictResolved;

    public PolicyConflictResolver(
        string localRootPath,
        string deviceId,
        ConflictPolicy policy = ConflictPolicy.KeepBoth,
        IConflictPromptHandler? promptHandler = null,
        ILogger<PolicyConflictResolver>? logger = null)
    {
        _localRootPath = Path.GetFullPath(localRootPath ?? throw new ArgumentNullException(nameof(localRootPath)));
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? Environment.MachineName : deviceId;
        Policy = policy;
        _promptHandler = promptHandler;
        _logger = logger ?? NullLogger<PolicyConflictResolver>.Instance;
    }

    public async Task<ConflictResolution> ResolveConflictAsync(FileConflictEventArgs conflict, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _logger.LogInformation("Conflict detected on '{Path}': Type={ConflictType}", conflict.Path, conflict.ConflictType);

        var relativePath = conflict.Path.Replace('/', Path.DirectorySeparatorChar);
        var localFullPath = Path.Combine(_localRootPath, relativePath);

        // Directories have no content hash and their mtime changes whenever child files are added/edited.
        // If both sides are directories, there is no real conflict; child files are synced independently.
        var isLocalDir = conflict.LocalItem?.IsDirectory == true || Directory.Exists(localFullPath);
        var isRemoteDir = conflict.RemoteItem?.IsDirectory == true;
        if (isLocalDir && isRemoteDir)
        {
            _logger.LogDebug("Skipping directory-vs-directory timestamp difference on '{Path}'.", conflict.Path);
            return ConflictResolution.Skip;
        }

        var localHash = conflict.LocalItem?.Hash;
        var remoteHash = conflict.RemoteItem?.Hash;

        // If local hash is missing, compute it directly from disk
        if (string.IsNullOrEmpty(localHash))
        {
            if (File.Exists(localFullPath))
            {
                try
                {
                    using var stream = new FileStream(localFullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    using var sha256 = System.Security.Cryptography.SHA256.Create();
                    var hashBytes = await sha256.ComputeHashAsync(stream, cancellationToken);
                    localHash = Convert.ToBase64String(hashBytes);
                }
                catch { }
            }
        }

        // Normalize if either hash is in hex format (64 chars)
        if (!string.IsNullOrEmpty(localHash) && localHash.Length == 64 && !localHash.EndsWith("="))
        {
            localHash = Common.HashConverter.HexToBase64(localHash) ?? localHash;
        }
        if (!string.IsNullOrEmpty(remoteHash) && remoteHash.Length == 64 && !remoteHash.EndsWith("="))
        {
            remoteHash = Common.HashConverter.HexToBase64(remoteHash) ?? remoteHash;
        }

        // Identical hashes mean identical content; no need to overwrite or create conflict files
        if (!string.IsNullOrEmpty(localHash) &&
            !string.IsNullOrEmpty(remoteHash) &&
            string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Conflict on '{Path}' resolved automatically as Skip (hashes match)", conflict.Path);
            EmitResolved(
                conflict,
                localHash,
                remoteHash,
                resolutionAction: "Skipped (identical content)",
                conflictCopyPath: null,
                howToResolve: "Both local and server copies already have identical content (matching SHA-256 hash). No action is required.");
            return ConflictResolution.Skip;
        }

        switch (Policy)
        {
            case ConflictPolicy.NewestWins:
                return ResolveNewestWins(conflict, localHash, remoteHash);

            case ConflictPolicy.Prompt when _promptHandler != null:
                return await ResolvePromptAsync(conflict, localHash, remoteHash, cancellationToken);

            case ConflictPolicy.KeepBoth:
            default:
                return ResolveKeepBoth(conflict, localHash, remoteHash);
        }
    }

    private ConflictResolution ResolveNewestWins(FileConflictEventArgs conflict, string? localHash, string? remoteHash)
    {
        if (!string.IsNullOrEmpty(localHash) &&
            !string.IsNullOrEmpty(remoteHash) &&
            string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
        {
            EmitResolved(
                conflict,
                localHash,
                remoteHash,
                resolutionAction: "Skipped (identical content)",
                conflictCopyPath: null,
                howToResolve: "Both local and server copies already have identical content (matching SHA-256 hash). No action is required.");
            return ConflictResolution.Skip;
        }

        var localMtime = conflict.LocalItem?.LastModified ?? DateTime.MinValue;
        var remoteMtime = conflict.RemoteItem?.LastModified ?? DateTime.MinValue;

        if (remoteMtime > localMtime)
        {
            _logger.LogInformation("Conflict on '{Path}' resolved as UseRemote (server newer: {Remote} > {Local})",
                conflict.Path, remoteMtime, localMtime);
            EmitResolved(
                conflict,
                localHash,
                remoteHash,
                resolutionAction: "Kept server version (newer)",
                conflictCopyPath: null,
                howToResolve: "Automatically resolved using the 'NewestWins' policy by downloading the newer server version. No action is required. To choose manually or preserve both copies in the future, change Conflict Policy in Settings.");
            return ConflictResolution.UseRemote;
        }
        else
        {
            _logger.LogInformation("Conflict on '{Path}' resolved as UseLocal (local newer: {Local} >= {Remote})",
                conflict.Path, localMtime, remoteMtime);
            EmitResolved(
                conflict,
                localHash,
                remoteHash,
                resolutionAction: "Kept local version (newer)",
                conflictCopyPath: null,
                howToResolve: "Automatically resolved using the 'NewestWins' policy by uploading your newer local version. No action is required. To choose manually or preserve both copies in the future, change Conflict Policy in Settings.");
            return ConflictResolution.UseLocal;
        }
    }

    private async Task<ConflictResolution> ResolvePromptAsync(
        FileConflictEventArgs conflict,
        string? localHash,
        string? remoteHash,
        CancellationToken cancellationToken)
    {
        var info = new ConflictPromptInfo(
            Path: conflict.Path,
            LocalSize: conflict.LocalItem?.Size ?? 0,
            LocalModifiedUtc: conflict.LocalItem?.LastModified ?? DateTime.MinValue,
            LocalHash: localHash,
            RemoteSize: conflict.RemoteItem?.Size ?? 0,
            RemoteModifiedUtc: conflict.RemoteItem?.LastModified ?? DateTime.MinValue,
            RemoteHash: remoteHash,
            DeviceName: _deviceId
        );

        var choice = await _promptHandler!.RequestResolutionAsync(info, cancellationToken);
        switch (choice)
        {
            case ConflictResolutionChoice.KeepLocal:
                EmitResolved(
                    conflict,
                    localHash,
                    remoteHash,
                    resolutionAction: "Kept local version (chosen by you)",
                    conflictCopyPath: null,
                    howToResolve: "Resolved by your selection in the conflict dialog. Your local version was kept and uploaded to the server. No further action is required.");
                return ConflictResolution.UseLocal;

            case ConflictResolutionChoice.KeepServer:
                EmitResolved(
                    conflict,
                    localHash,
                    remoteHash,
                    resolutionAction: "Kept server version (chosen by you)",
                    conflictCopyPath: null,
                    howToResolve: "Resolved by your selection in the conflict dialog. The server version was downloaded and replaced the local file. No further action is required.");
                return ConflictResolution.UseRemote;

            case ConflictResolutionChoice.KeepBoth:
                return ResolveKeepBoth(conflict, localHash, remoteHash);

            default:
                EmitResolved(
                    conflict,
                    localHash,
                    remoteHash,
                    resolutionAction: "Skipped",
                    conflictCopyPath: null,
                    howToResolve: "Conflict resolution was skipped. The file will be re-evaluated on the next sync.");
                return ConflictResolution.Skip;
        }
    }

    private ConflictResolution ResolveKeepBoth(FileConflictEventArgs conflict, string? localHash, string? remoteHash)
    {
        try
        {
            var relativePath = conflict.Path.Replace('/', Path.DirectorySeparatorChar);
            var localFullPath = Path.Combine(_localRootPath, relativePath);

            // Double check if local content is identical to remote before creating any conflict files
            if (!string.IsNullOrEmpty(localHash) &&
                !string.IsNullOrEmpty(remoteHash) &&
                string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("KeepBoth: Content is identical for '{Path}'; skipping conflict creation.", conflict.Path);
                EmitResolved(
                    conflict,
                    localHash,
                    remoteHash,
                    resolutionAction: "Skipped (identical content)",
                    conflictCopyPath: null,
                    howToResolve: "Both local and server copies already have identical content (matching SHA-256 hash). No action is required.");
                return ConflictResolution.Skip;
            }

            if (File.Exists(localFullPath))
            {
                var dir = Path.GetDirectoryName(localFullPath) ?? _localRootPath;
                var fileName = Path.GetFileNameWithoutExtension(localFullPath);
                var extension = Path.GetExtension(localFullPath);
                var timestamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");

                var conflictFileName = $"{fileName} (conflict {_deviceId} {timestamp}){extension}";
                var conflictFullPath = Path.Combine(dir, conflictFileName);

                File.Copy(localFullPath, conflictFullPath, overwrite: true);
                var conflictRelPath = Path.GetRelativePath(_localRootPath, conflictFullPath).Replace('\\', '/');
                _logger.LogInformation("KeepBoth: Preserved local conflict copy as '{ConflictFile}'", conflictFileName);

                EmitResolved(
                    conflict,
                    localHash,
                    remoteHash,
                    resolutionAction: "Kept both copies",
                    conflictCopyPath: conflictRelPath,
                    howToResolve: $"The server version was downloaded to '{conflict.Path}' and your local copy was saved alongside it as '{conflictRelPath}'. Open both files, merge any changes you want to keep into '{conflict.Path}', and delete '{conflictRelPath}' once finished.");

                // Now use remote so that the original file is overwritten with the server version
                return ConflictResolution.UseRemote;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create conflict copy for '{Path}' during KeepBoth", conflict.Path);
        }

        // Fallback if local file does not exist or copy fails
        EmitResolved(
            conflict,
            localHash,
            remoteHash,
            resolutionAction: "Kept server version",
            conflictCopyPath: null,
            howToResolve: $"The server version was downloaded to '{conflict.Path}' because no local copy could be preserved. Check '{conflict.Path}' (and '.foldersyncer/trash/' if a local file was recently removed) to verify your data.");
        return ConflictResolution.UseRemote;
    }

    private void EmitResolved(
        FileConflictEventArgs conflict,
        string? localHash,
        string? remoteHash,
        string resolutionAction,
        string? conflictCopyPath,
        string howToResolve)
    {
        var details = new ConflictActivityDetails
        {
            TimestampUtc = DateTime.UtcNow,
            Path = conflict.Path.Replace('\\', '/'),
            ConflictType = conflict.ConflictType.ToString(),
            ConflictTypeDescription = DescribeConflictType(conflict.ConflictType),
            PolicyUsed = Policy.ToString(),
            ResolutionAction = resolutionAction,
            ConflictCopyPath = conflictCopyPath,
            HowToResolve = howToResolve,
            LocalSize = conflict.LocalItem?.Size,
            LocalModifiedUtc = conflict.LocalItem?.LastModified,
            LocalHash = localHash,
            RemoteSize = conflict.RemoteItem?.Size,
            RemoteModifiedUtc = conflict.RemoteItem?.LastModified,
            RemoteHash = remoteHash
        };

        ConflictResolved?.Invoke(this, details);
    }

    private static string DescribeConflictType(ConflictType conflictType)
    {
        return conflictType.ToString() switch
        {
            "BothModified" => "Both the local file and server file were modified since the last sync.",
            "DeletedLocallyModifiedRemotely" => "The file was deleted locally while it was modified on the server.",
            "ModifiedLocallyDeletedRemotely" => "The file was modified locally while it was deleted on the server.",
            "TypeMismatch" => "One side is a file while the other side is a folder with the same name.",
            "FileDirectoryConflict" => "One side is a file while the other side is a folder with the same name.",
            _ => $"Conflicting changes detected ({conflictType})."
        };
    }
}

