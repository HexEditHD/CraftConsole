using CraftConsole.Core.Models;
using CraftConsole.Web.Services;

namespace CraftConsole.Web.Api;

/// <summary>Backup jobs and scheduled tasks.</summary>
public static class AutomationApi
{
    public record RestoreRequest(string Archive, string TargetDirectory);
    public record SetEnabledRequest(bool Enabled);

    private static async Task<List<Guid>> BackupIdsAsync(BackupService backups)
        => (await backups.SnapshotAsync()).Select(j => j.Id).ToList();

    public static void MapAutomationApi(this IEndpointRouteBuilder app)
    {
        // ── Backups ───────────────────────────────────────────────────────
        app.MapGet("/api/backups", async (BackupService backups) =>
            Results.Json(new { Jobs = await backups.SnapshotAsync() }, Json.Options)).RequireRole(Role.Operator);

        app.MapPost("/api/backups", async (BackupJob job, BackupService backups) =>
            AutomationValidator.ValidateBackupJob(job, await backups.SnapshotAsync()) is { } error
                ? Results.BadRequest(new { Message = error })
                : Results.Json(await backups.AddAsync(job), Json.Options)).RequireRole(Role.Admin);

        app.MapPut("/api/backups/{id:guid}", async (Guid id, BackupJob job, BackupService backups) =>
            AutomationValidator.ValidateBackupJob(job, (await backups.SnapshotAsync()).Where(j => j.Id != id)) is { } error
                ? Results.BadRequest(new { Message = error })
                : await backups.UpdateAsync(id, job) ? Results.NoContent() : Results.NotFound())
            .RequireRole(Role.Admin);

        app.MapDelete("/api/backups/{id:guid}", async (Guid id, BackupService backups) =>
            await backups.DeleteAsync(id) ? Results.NoContent() : Results.NotFound())
            .RequireRole(Role.Admin);

        app.MapPost("/api/backups/{id:guid}/run", async (Guid id, BackupService backups) =>
        {
            try
            {
                return await backups.RunAsync(id) ? Results.Accepted() : Results.NotFound();
            }
            catch (BackupService.BackupDisabledException ex)
            {
                return Results.BadRequest(new { ex.Message });
            }
            catch (BackupService.BackupAlreadyRunningException ex)
            {
                return Results.Conflict(new { ex.Message });
            }
        }).RequireRole(Role.Operator);

        app.MapGet("/api/backups/{id:guid}/archives", async (Guid id, BackupService backups) =>
            await backups.ListArchivesAsync(id) is { } archives
                ? Results.Json(new { Archives = archives }, Json.Options)
                : Results.NotFound())
            .RequireRole(Role.Operator);

        // Admin-only: TargetDirectory is client-supplied and only Path.GetFullPath'd,
        // so this endpoint is effectively an arbitrary host write for whoever can call it.
        //
        // The check is on the folder being written to, not on the server being viewed: with
        // several servers, either one can be running while the other is selected.
        app.MapPost("/api/backups/{id:guid}/restore",
            async (Guid id, RestoreRequest req, BackupService backups, ProfilesService profiles, ServerRegistry registry) =>
        {
            // Restoring over a live world would fight the server for file handles
            // and be silently overwritten by the next autosave.
            if (req.TargetDirectory?.Contains('\0') == true)
                return Results.BadRequest(new { Message = "That folder name isn't valid." });

            if (!string.IsNullOrWhiteSpace(req.TargetDirectory)
                && registry.RunningServerUsing(req.TargetDirectory) is { } running)
                return Results.BadRequest(new
                {
                    Message = $"Stop \"{running}\" before restoring here — restoring over a running world would corrupt it."
                });

            // An RCON server's folder isn't known, so go by the server the job belongs to.
            var job = (await backups.SnapshotAsync()).FirstOrDefault(j => j.Id == id);
            var owner = job?.ServerId is { } serverId
                ? registry.TryGet(serverId)
                : await ServerScope.ResolveActiveAsync(profiles, registry);
            if (owner is { ActiveProfile.Mode: ConnectionMode.Rcon, Status: not (ServerStatus.Stopped or ServerStatus.Crashed) })
                return Results.BadRequest(new
                {
                    Message = $"Stop or disconnect \"{owner.ActiveProfile.Name}\" before restoring a backup — restoring over a running world would corrupt it."
                });

            try
            {
                await backups.RestoreAsync(id, req.Archive, req.TargetDirectory);
                return Results.NoContent();
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { ex.Message });
            }
        }).RequireRole(Role.Admin);

        // ── Scheduled tasks ───────────────────────────────────────────────
        app.MapGet("/api/tasks", (SchedulerService scheduler) =>
            Results.Json(new { Tasks = scheduler.Snapshot() }, Json.Options)).RequireRole(Role.Admin);

        app.MapPost("/api/tasks", async (ScheduledTask task, SchedulerService scheduler, BackupService backups) =>
            AutomationValidator.ValidateTask(task, await BackupIdsAsync(backups)) is { } error
                ? Results.BadRequest(new { Message = error })
                : Results.Json(await scheduler.AddAsync(task), Json.Options)).RequireRole(Role.Admin);

        app.MapPut("/api/tasks/{id:guid}", async (Guid id, ScheduledTask task, SchedulerService scheduler, BackupService backups) =>
            AutomationValidator.ValidateTask(task, await BackupIdsAsync(backups)) is { } error
                ? Results.BadRequest(new { Message = error })
                : await scheduler.UpdateAsync(id, task) ? Results.NoContent() : Results.NotFound())
            .RequireRole(Role.Admin);

        app.MapPost("/api/tasks/{id:guid}/enabled", async (Guid id, SetEnabledRequest req, SchedulerService scheduler) =>
            await scheduler.SetEnabledAsync(id, req.Enabled) ? Results.NoContent() : Results.NotFound())
            .RequireRole(Role.Admin);

        app.MapDelete("/api/tasks/{id:guid}", async (Guid id, SchedulerService scheduler) =>
            await scheduler.DeleteAsync(id) ? Results.NoContent() : Results.NotFound())
            .RequireRole(Role.Admin);

        app.MapPost("/api/tasks/{id:guid}/run", async (Guid id, SchedulerService scheduler) =>
            await scheduler.RunNowAsync(id) ? Results.Accepted() : Results.NotFound())
            .RequireRole(Role.Admin);
    }
}
