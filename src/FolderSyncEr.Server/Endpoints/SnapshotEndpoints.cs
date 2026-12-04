using System.Security.Claims;
using FolderSyncEr.Contracts;
using FolderSyncEr.Server.Services;
using Microsoft.AspNetCore.Mvc;

namespace FolderSyncEr.Server.Endpoints;

public static class SnapshotEndpoints
{
    public static IEndpointRouteBuilder MapSnapshotEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api/snapshots").RequireAuthorization().WithTags("Snapshots");

        // GET /api/snapshots/folders
        group.MapGet("folders", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var folders = await snapshotService.ListFoldersAsync(userId, ct);
            return Results.Ok(folders);
        })
        .WithName("ListSnapshotFolders");

        // GET /api/snapshots?folder=
        group.MapGet("", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromQuery] string folder,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var snapshots = await snapshotService.ListSnapshotsAsync(userId, folder, ct);
            return Results.Ok(snapshots);
        })
        .WithName("ListFolderSnapshots");

        // POST /api/snapshots
        group.MapPost("", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromBody] CreateSnapshotRequest request,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var deviceId = GetDeviceId(user);
            var result = await snapshotService.CreateSnapshotAsync(userId, request.FolderPath, request.Name, deviceId, ct);
            if (!result.Success)
            {
                return MapFailure(result.Status, result.Error);
            }

            return Results.Created($"/api/snapshots/{result.Value!.Id}", result.Value);
        })
        .WithName("CreateSnapshot");

        // PATCH /api/snapshots/{id}
        group.MapPatch("{id}", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromRoute] string id,
            [FromBody] RenameSnapshotRequest request,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var deviceId = GetDeviceId(user);
            var result = await snapshotService.RenameSnapshotAsync(userId, id, request.Name, deviceId, ct);
            return result.Success ? Results.Ok(result.Value) : MapFailure(result.Status, result.Error);
        })
        .WithName("RenameSnapshot");

        // GET /api/snapshots/{id}/restore-preview
        group.MapGet("{id}/restore-preview", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromRoute] string id,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var result = await snapshotService.GetRestorePreviewAsync(userId, id, ct);
            return result.Success ? Results.Ok(result.Value) : MapFailure(result.Status, result.Error);
        })
        .WithName("GetSnapshotRestorePreview");

        // POST /api/snapshots/{id}/restore
        group.MapPost("{id}/restore", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromRoute] string id,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var deviceId = GetDeviceId(user);
            var result = await snapshotService.RestoreSnapshotAsync(userId, id, deviceId, ct);
            return result.Success ? Results.Ok(result.Value) : MapFailure(result.Status, result.Error);
        })
        .WithName("RestoreSnapshot");

        // DELETE /api/snapshots/{id}
        group.MapDelete("{id}", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromRoute] string id,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var deviceId = GetDeviceId(user);
            var result = await snapshotService.DeleteSnapshotAsync(userId, id, deviceId, ct);
            return result.Success ? Results.Ok(result.Value) : MapFailure(result.Status, result.Error);
        })
        .WithName("DeleteSnapshot");

        // DELETE /api/snapshots?folder=
        group.MapDelete("", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromQuery] string folder,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var deviceId = GetDeviceId(user);
            var result = await snapshotService.DeleteAllSnapshotsAsync(userId, folder, deviceId, ct);
            return result.Success ? Results.Ok(result.Value) : MapFailure(result.Status, result.Error);
        })
        .WithName("DeleteAllFolderSnapshots");

        // GET /api/snapshots/{id}/export
        group.MapGet("{id}/export", async (
            ClaimsPrincipal user,
            ISnapshotService snapshotService,
            [FromRoute] string id,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            var deviceId = GetDeviceId(user);
            var (zipStream, fileName, error) = await snapshotService.ExportSnapshotZipAsync(userId, id, deviceId, ct);
            if (zipStream == null)
            {
                return Results.NotFound(new ProblemDetails
                {
                    Title = "Snapshot Not Found",
                    Detail = error ?? "Snapshot not found.",
                    Status = StatusCodes.Status404NotFound
                });
            }

            return Results.File(zipStream, "application/zip", fileName ?? "snapshot.zip");
        })
        .WithName("ExportSnapshotZip");

        return app;
    }

    private static IResult MapFailure(SnapshotOpStatus status, string? error) => status switch
    {
        SnapshotOpStatus.NotFound => Results.NotFound(new ProblemDetails
        {
            Title = "Not Found",
            Detail = error ?? "Snapshot or folder not found.",
            Status = StatusCodes.Status404NotFound
        }),
        SnapshotOpStatus.Conflict => Results.Conflict(new ProblemDetails
        {
            Title = "Conflict",
            Detail = error ?? "Snapshot conflict.",
            Status = StatusCodes.Status409Conflict
        }),
        _ => Results.BadRequest(new ProblemDetails
        {
            Title = "Invalid Request",
            Detail = error ?? "Invalid snapshot request.",
            Status = StatusCodes.Status400BadRequest
        })
    };

    private static int GetUserId(ClaimsPrincipal user)
    {
        var idStr = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return int.Parse(idStr!);
    }

    private static string? GetDeviceId(ClaimsPrincipal user) => user.FindFirstValue("did");
}
