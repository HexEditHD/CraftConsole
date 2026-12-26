using System.Net;
using CraftConsole.Core.Models;
using CraftConsole.Infrastructure.Config;
using CraftConsole.Infrastructure.Http;

namespace CraftConsole.Web.Services;

public record ModrinthRequiredDependency(string ProjectId, string ProjectTitle);

/// <summary>
/// Installed is empty and NeedsDependencyConfirmation is true when the chosen
/// version has required dependencies the caller hasn't confirmed yet — nothing
/// is written to disk in that case. Call InstallAsync again with
/// includeDependencies: true to install the version and every required
/// dependency together. Warnings covers partial successes — the file is
/// installed, but something adjacent needs a human (most often: a stale jar
/// from a previous version couldn't be removed because the server is running).
/// </summary>
public record ModrinthInstallResult(
    bool NeedsDependencyConfirmation,
    List<ModrinthRequiredDependency> RequiredDependencies,
    List<ModrinthInstall> Installed,
    List<string> Warnings);

/// <summary>
/// Unavailable is set instead of throwing when one project's own check fails
/// (deleted, renamed, no compatible version left) — one bad row must not
/// blank the whole list. UpdateAvailable compares against the newest
/// *compatible* version, not a semver comparison, since CheckUpdatesAsync
/// already filters by loader and Minecraft version the same way
/// GetVersionsAsync does.
/// </summary>
public record ModrinthUpdateStatus(
    string ProjectId, string InstalledVersionId, string InstalledVersionNumber,
    string? LatestVersionId, string? LatestVersionNumber, string? LatestVersionType, DateTimeOffset? LatestDatePublished,
    bool UpdateAvailable, string? Unavailable);

/// <summary>
/// Search and install orchestration for the Plugins screen's Browse tab.
/// Search and version listing work off the profile alone — they're pure
/// network calls — so they're available for a profile that has never been
/// started. Install/list/remove take a resolved supervisor instead, the same
/// gate WorkspaceApi's plugin/file routes already use, since writing into
/// plugins/ or mods/ needs a known local working directory the same way
/// editing a config file does.
/// </summary>
public sealed class ModrinthService
{
    private readonly ModrinthClient _client;
    private readonly DownloadService _downloader;
    private readonly JsonFileStore<List<ModrinthInstall>> _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<ModrinthInstall>? _installs;

    public ModrinthService(ModrinthClient client, DownloadService downloader, SettingsHolder settings)
    {
        _client = client;
        _downloader = downloader;
        _store = new JsonFileStore<List<ModrinthInstall>>(settings.AppDataPath, "modrinth-installs.json");
    }

    /// <summary>
    /// (project type, OR-matched loader categories) for a server type, or a
    /// null project type for Vanilla, which has no plugin or mod system.
    /// A Paper/Purpur profile also matches "spigot"/"bukkit" plugins since
    /// most declare only one of the three even though all are compatible.
    /// </summary>
    private static (string? ProjectType, List<string> Loaders) LoaderInfo(ServerType type) => type switch
    {
        ServerType.Paper => ("plugin", ["paper", "spigot", "bukkit"]),
        ServerType.Purpur => ("plugin", ["purpur", "paper", "spigot", "bukkit"]),
        ServerType.Spigot => ("plugin", ["spigot", "bukkit"]),
        ServerType.Fabric => ("mod", ["fabric"]),
        ServerType.Forge => ("mod", ["forge"]),
        ServerType.NeoForge => ("mod", ["neoforge"]),
        _ => (null, []),
    };

    private static string TargetFolder(ServerType type) => LoaderInfo(type).ProjectType == "mod" ? "mods" : "plugins";

    public Task<ModrinthSearchResult> SearchAsync(
        ServerProfile profile, string query, int offset, int limit, CancellationToken ct)
    {
        var (projectType, loaders) = LoaderInfo(profile.Type);
        return projectType is null
            ? Task.FromResult(new ModrinthSearchResult([], 0))
            : _client.SearchAsync(query, projectType, loaders, profile.MinecraftVersion, offset, limit, ct);
    }

    public Task<List<ModrinthVersion>> GetVersionsAsync(ServerProfile profile, string projectId, CancellationToken ct)
    {
        var (_, loaders) = LoaderInfo(profile.Type);
        return _client.GetProjectVersionsAsync(projectId, loaders, profile.MinecraftVersion, ct);
    }

    public async Task<ModrinthInstallResult> InstallAsync(
        ServerSupervisor sup, string versionId, bool includeDependencies, CancellationToken ct)
    {
        if (sup.LocalFileUnavailableReason is { } reason)
            throw new InvalidOperationException(reason);
        var profile = sup.ActiveProfile!;
        if (LoaderInfo(profile.Type).ProjectType is null)
            throw new InvalidOperationException($"{profile.Type} has no plugin or mod system to install into.");

        var version = await _client.GetVersionAsync(versionId, ct);
        // Worked out before anything is written, so a failed lookup leaves the server untouched.
        var (toInstall, missing) = await ResolveDependenciesAsync(sup, version, ct);

        if (toInstall.Count + missing.Count > 0 && !includeDependencies)
        {
            List<ModrinthRequiredDependency> deps = [];
            foreach (var id in toInstall.Select(v => v.ProjectId).Concat(missing))
                deps.Add(new ModrinthRequiredDependency(id, await TitleOrIdAsync(id, ct)));
            return new ModrinthInstallResult(true, deps, [], []);
        }

        List<ModrinthInstall> installed = [];
        List<string> warnings = [];
        var (primary, primaryWarning) = await InstallOneAsync(sup, version, isDependency: false, ct);
        installed.Add(primary!);
        if (primaryWarning is not null) warnings.Add(primaryWarning);

        foreach (var dep in toInstall)
        {
            // The file the user asked for is in place by now, so a dependency that can't be
            // fetched is something to tell them about, not a failed install.
            try
            {
                var (depInstall, depWarning) = await InstallOneAsync(sup, dep, isDependency: true, ct);
                if (depInstall is not null) installed.Add(depInstall);
                if (depWarning is not null) warnings.Add(depWarning);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                warnings.Add($"A required dependency was not installed: {ex.Message}");
            }
        }
        foreach (var id in missing)
            warnings.Add($"\"{await TitleOrIdAsync(id, ct)}\" is listed as required but has no file for this server, so it was not installed.");

        return new ModrinthInstallResult(false, [], installed, warnings);
    }

    /// <summary>
    /// Every required dependency, including those of the dependencies themselves, that isn't
    /// installed yet. Missing holds the ones with no version for this server.
    /// </summary>
    private async Task<(List<ModrinthVersion> ToInstall, List<string> Missing)> ResolveDependenciesAsync(
        ServerSupervisor sup, ModrinthVersion version, CancellationToken ct)
    {
        var profile = sup.ActiveProfile!;
        var (_, loaders) = LoaderInfo(profile.Type);
        var dir = Path.Combine(profile.WorkingDirectory, TargetFolder(profile.Type));
        var present = (await ListInstalledAsync(sup))
            .Where(i => File.Exists(Path.Combine(dir, i.FileName))).Select(i => i.ProjectId).ToHashSet();

        List<ModrinthVersion> toInstall = [];
        List<string> missing = [];
        HashSet<string> seen = [version.ProjectId];
        Queue<ModrinthDependency> pending = new(RequiredBy(version));
        while (pending.TryDequeue(out var dep))
        {
            if (dep.ProjectId is { } known && seen.Contains(known)) continue;

            ModrinthVersion? pick = null;
            try
            {
                if (dep.VersionId is { } versionId)
                    pick = await _client.GetVersionAsync(versionId, ct);
                else if (dep.ProjectId is { } id
                         && await _client.GetProjectVersionsAsync(id, loaders, profile.MinecraftVersion, ct) is { Count: > 0 } versions)
                    pick = NewestFile.Pick(versions, v => v.VersionType);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { /* deleted: counts as missing */ }

            // A dependency may name only a version, so its project can be unknown until here.
            // One that names neither is just a file name, which there is no way to look up.
            if ((pick?.ProjectId ?? dep.ProjectId) is not { } projectId || !seen.Add(projectId)) continue;

            if (pick is null)
            {
                if (!present.Contains(projectId)) missing.Add(projectId);
                continue;
            }
            // The same file may have come from CurseForge or by hand, which isn't tracked here.
            if (!present.Contains(projectId) && !File.Exists(Path.Combine(dir, Path.GetFileName(PrimaryFile(pick).FileName)))) toInstall.Add(pick);
            foreach (var next in RequiredBy(pick)) pending.Enqueue(next);
        }
        return (toInstall, missing);

        static IEnumerable<ModrinthDependency> RequiredBy(ModrinthVersion v)
            => v.Dependencies.Where(d => d.DependencyType == "required");
    }

    /// <summary>A dependency can point at a project that has since been deleted.</summary>
    private async Task<string> TitleOrIdAsync(string projectId, CancellationToken ct)
    {
        try { return await _client.GetProjectTitleAsync(projectId, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return $"Modrinth project {projectId}"; }
    }

    private static ModrinthFile PrimaryFile(ModrinthVersion version)
        => version.Files.FirstOrDefault(f => f.Primary) ?? version.Files.First();

    private async Task<(ModrinthInstall? Install, string? Warning)> InstallOneAsync(
        ServerSupervisor sup, ModrinthVersion version, bool isDependency, CancellationToken ct)
    {
        var profile = sup.ActiveProfile!;
        var dir = Path.Combine(profile.WorkingDirectory, TargetFolder(profile.Type));
        Directory.CreateDirectory(dir);

        var file = PrimaryFile(version);
        // Modrinth-supplied, not user input, but it still flows into a filesystem
        // path — GetFileName strips any directory component defensively.
        var fileName = Path.GetFileName(file.FileName);

        // A re-install of this project replaces the tracked entry (see TrackAsync
        // below) — look up what it's replacing before writing, so the writer can
        // clean up the old file when the new one has a different name.
        var previousFileName = (await LoadAsync())
            .FirstOrDefault(i => i.ServerId == sup.ServerId && i.ProjectId == version.ProjectId)?.FileName;
        var (written, warning) = await InstalledJarWriter.WriteAsync(
            _downloader, file.Url, dir, fileName, previousFileName, isDependency, ct);
        if (!written) return (null, null);

        var install = new ModrinthInstall
        {
            ServerId = sup.ServerId,
            ProjectId = version.ProjectId,
            ProjectTitle = await _client.GetProjectTitleAsync(version.ProjectId, ct),
            VersionId = version.Id,
            VersionNumber = version.VersionNumber,
            FileName = fileName,
            InstalledAt = DateTimeOffset.UtcNow,
        };
        await TrackAsync(install);
        return (install, warning);
    }

    public async Task<List<ModrinthInstall>> ListInstalledAsync(ServerSupervisor sup)
        => [.. (await LoadAsync()).Where(i => i.ServerId == sup.ServerId)];

    /// <summary>
    /// Takes the profile, not a supervisor — CheckUpdatesAsync must work for a
    /// profile whose server has never been started this run, and a supervisor
    /// signature would deref sup.ActiveProfile! for LoaderInfo (the same NRE
    /// InstallAsync/RemoveAsync used to have). ServerSupervisor.ServerId is the
    /// profile id, so filtering by profile.Id is exactly what ListInstalledAsync
    /// does with a supervisor.
    /// </summary>
    public async Task<List<ModrinthUpdateStatus>> CheckUpdatesAsync(ServerProfile profile, CancellationToken ct)
    {
        var installs = (await LoadAsync()).Where(i => i.ServerId == profile.Id).ToList();
        if (installs.Count == 0) return [];

        var (_, loaders) = LoaderInfo(profile.Type);
        List<ModrinthUpdateStatus> result = [];
        // Sequential, not Task.WhenAll — no reason to fan a modpack-sized
        // check out in parallel and risk tripping a rate limit.
        foreach (var install in installs)
        {
            try
            {
                var versions = await _client.GetProjectVersionsAsync(install.ProjectId, loaders, profile.MinecraftVersion, ct);
                if (versions.Count == 0)
                {
                    result.Add(new ModrinthUpdateStatus(
                        install.ProjectId, install.VersionId, install.VersionNumber,
                        null, null, null, null,
                        false, "No version compatible with this server is published any more."));
                    continue;
                }

                var latest = NewestFile.Pick(versions, v => v.VersionType, v => v.Id == install.VersionId);
                result.Add(new ModrinthUpdateStatus(
                    install.ProjectId, install.VersionId, install.VersionNumber,
                    latest.Id, latest.VersionNumber, latest.VersionType, latest.DatePublished,
                    latest.Id != install.VersionId, null));
            }
            catch (HttpRequestException ex)
            {
                // One project failing to check (deleted, renamed) must not
                // blank the rest of the list.
                result.Add(new ModrinthUpdateStatus(
                    install.ProjectId, install.VersionId, install.VersionNumber,
                    null, null, null, null,
                    false, $"Could not check: {ex.Message}"));
            }
        }
        return result;
    }

    public async Task<bool> RemoveAsync(ServerSupervisor sup, string projectId)
    {
        var install = (await ListInstalledAsync(sup)).FirstOrDefault(i => i.ProjectId == projectId);
        if (install is null) return false;

        // A tracked install can outlive the process that made it — the store
        // has no cleanup of its own — so this can be reached for a profile that
        // has never been started this run, whose ActiveProfile is still null.
        if (sup.LocalFileUnavailableReason is { } reason)
            throw new InvalidOperationException(reason);

        var path = Path.Combine(sup.ActiveProfile!.WorkingDirectory, TargetFolder(sup.ActiveProfile.Type), install.FileName);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Don't drop the tracking row on a failed delete — that would orphan
            // the file on disk with nothing left pointing at it, and no way to
            // retry from the UI.
            throw new InvalidOperationException(
                $"Could not remove \"{install.FileName}\" — if the server is running it may be " +
                "holding it open. Stop it and try again.", ex);
        }

        await _gate.WaitAsync();
        try
        {
            _installs!.RemoveAll(i => i.ServerId == sup.ServerId && i.ProjectId == projectId);
            await _store.SaveAsync(_installs);
        }
        finally { _gate.Release(); }
        return true;
    }

    private async Task<List<ModrinthInstall>> LoadAsync()
    {
        await _gate.WaitAsync();
        try { _installs ??= await _store.LoadAsync() ?? []; return _installs; }
        finally { _gate.Release(); }
    }

    private async Task TrackAsync(ModrinthInstall install)
    {
        await _gate.WaitAsync();
        try
        {
            _installs ??= await _store.LoadAsync() ?? [];
            // A re-install of the same project (an update, or retrying after a
            // failed dependency) replaces its own tracking entry rather than
            // appending a duplicate.
            _installs.RemoveAll(i => i.ServerId == install.ServerId && i.ProjectId == install.ProjectId);
            _installs.Add(install);
            await _store.SaveAsync(_installs);
        }
        finally { _gate.Release(); }
    }
}
