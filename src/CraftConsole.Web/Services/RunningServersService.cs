using CraftConsole.Core.Models;
using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

/// <summary>
/// Reunites the panel with servers that were already running when it started — after an
/// upgrade, a reinstall or a crash of the panel. Ones a profile already describes are
/// reconnected automatically at startup; the rest are offered for a new profile, since
/// what the panel manages is the user's choice.
/// </summary>
public sealed class RunningServersService(
    RunningServerDetector detector, ProfilesService profiles, ServerRegistry registry,
    ILogger<RunningServersService> log) : BackgroundService
{
    public sealed record FoundServer(
        int Pid, string Name, ServerType Type, string MinecraftVersion,
        string? WorkingDirectory, int Port, int MinRamMb, int MaxRamMb, DateTimeOffset StartedAt,
        IReadOnlyList<string> ExtraArguments, string? Problem,
        Guid? ProfileId, string? ProfileName);

    // Two clicks, or two admins, must not make two profiles for one server.
    private readonly SemaphoreSlim _adoptGate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // scanning must not hold up startup
        try
        {
            if ((await profiles.ListAsync()).All(p => p.Mode != ConnectionMode.Managed)) return;

            foreach (var server in detector.FindAll().Where(s => s.Problem is null))
            {
                if (registry.OwnerOf(server.Process.Pid) is not null) continue;
                if (await FindProfileAsync(server) is not { } profile) continue;
                try
                {
                    await registry.GetOrCreate(profile.Id).StartAsync(profile, stoppingToken);
                    log.LogInformation("Reconnected \"{Name}\" to its running server (process {Pid})",
                        profile.Name, server.Process.Pid);
                }
                catch (InvalidOperationException ex)
                {
                    log.LogWarning(ex, "Could not reconnect \"{Name}\" to its running server", profile.Name);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Looking for running servers failed");
        }
    }

    /// <summary>Running servers this panel isn't already connected to.</summary>
    public async Task<List<FoundServer>> ListAsync()
    {
        var found = new List<FoundServer>();
        foreach (var s in detector.FindAll())
        {
            if (registry.OwnerOf(s.Process.Pid) is not null) continue;
            var profile = await FindProfileAsync(s);
            found.Add(new FoundServer(
                s.Process.Pid, s.Name, s.Type, s.MinecraftVersion, s.WorkingDirectory, s.Port,
                s.MinRamMb, s.MaxRamMb, s.Process.StartedAt, s.ExtraArguments, s.Problem,
                profile?.Id, profile?.Name));
        }
        return found;
    }

    /// <summary>
    /// Connects to a running server, creating its profile first if there is none, and
    /// makes it the active one. Only the pid comes from the caller; everything that goes
    /// into the profile is read from the process again here.
    /// </summary>
    public async Task<ServerProfile> AdoptAsync(int pid)
    {
        await _adoptGate.WaitAsync();
        try
        {
            var server = detector.FindAll().FirstOrDefault(s => s.Process.Pid == pid)
                ?? throw new InvalidOperationException("That server is no longer running.");
            if (server.Problem is { } problem) throw new InvalidOperationException(problem);
            if (registry.OwnerOf(pid) is { } owner)
                throw new InvalidOperationException(
                    $"The panel is already connected to this server as \"{owner.ActiveProfile?.Name}\".");

            var existing = await FindProfileAsync(server);
            var profile = existing ?? await profiles.AddAsync(server.ToProfile());
            try
            {
                var supervisor = registry.GetOrCreate(profile.Id);
                await supervisor.StartAsync(profile);
            }
            catch when (existing is null)
            {
                await profiles.DeleteAsync(profile.Id);
                await registry.RemoveAsync(profile.Id);
                throw;
            }
            await profiles.SetActiveAsync(profile.Id);
            return profile;
        }
        finally { _adoptGate.Release(); }
    }

    /// <summary>The managed profile for this server's folder; the active one if several share it.</summary>
    private async Task<ServerProfile?> FindProfileAsync(RunningServer server)
    {
        if (server.WorkingDirectory is not { } dir) return null;
        var matches = (await profiles.ListAsync())
            .Where(p => p.Mode == ConnectionMode.Managed
                && ServerRegistry.FolderOf(p) is { } folder && RunningServerDetector.SameDirectory(folder, dir))
            .ToList();
        var active = await profiles.GetActiveAsync();
        return matches.FirstOrDefault(p => p.Id == active?.Id) ?? matches.FirstOrDefault();
    }
}
