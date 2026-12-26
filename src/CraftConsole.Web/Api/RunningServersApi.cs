using CraftConsole.Web.Services;

namespace CraftConsole.Web.Api;

/// <summary>Minecraft servers already running on this machine, and turning one into a profile.</summary>
public static class RunningServersApi
{
    public static void MapRunningServersApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/running-servers", async (RunningServersService running) =>
            Results.Json(new { Servers = await running.ListAsync() }, Json.Options)).RequireRole(Role.Admin);

        app.MapPost("/api/running-servers/{pid:int}/adopt", async (int pid, RunningServersService running) =>
        {
            try { return Results.Json(await running.AdoptAsync(pid), Json.Options); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { ex.Message }); }
        }).RequireRole(Role.Admin);
    }
}
