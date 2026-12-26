using System.Net;
using CraftConsole.Core.Models;
using CraftConsole.Infrastructure.Config;
using CraftConsole.Infrastructure.Http;

namespace CraftConsole.Web.Services;

public record CurseForgeRequiredDependency(int ModId, string ModName);

/// <summary>VersionMatched is false when nothing is tagged for the server's Minecraft version and Files lists other versions instead.</summary>
public record CurseForgeFileList(List<CurseForgeFile> Files, bool VersionMatched);

/// <summary>Same shape and reasoning as ModrinthInstallResult — see its own doc comment.</summary>
public record CurseForgeInstallResult(
    bool NeedsDependencyConfirmation,
    List<CurseForgeRequiredDependency> RequiredDependencies,
    List<CurseForgeInstall> Installed,
    List<string> Warnings);

/// <summary>
/// Unavailable is set instead of throwing when one mod's own check fails (its
/// files 404, its class id no longer applies, …) — one bad row must not blank
/// the whole list. UpdateAvailable compares against the newest *compatible*
/// file, not a semver comparison, since CheckUpdatesAsync already filters by
/// loader and Minecraft version (see GetCompatibleFilesAsync).
/// </summary>
public record CurseForgeUpdateStatus(
    int ModId, int InstalledFileId, string InstalledFileName,
    int? LatestFileId, string? LatestDisplayName, string? LatestReleaseType, DateTimeOffset? LatestFileDate,
    bool UpdateAvailable, string? Unavailable);

/// <summary>
/// CurseForge's counterpart to ModrinthService — same shape and the same
/// reasoning throughout (search/file-listing work off the profile alone and
/// don't require a started server; install/list/remove need a resolved
/// supervisor). The one addition CurseForge needs that Modrinth doesn't is an
/// API key, required on every call — RequireApiKeyAsync below is the single
/// place that's enforced.
/// </summary>
public sealed class CurseForgeService
{
    // CurseForge's Minecraft (gameId 432) root category ids: Mods and Bukkit
    // Plugins are separate classes, not a "categories" facet the way Modrinth
    // treats loaders — https://api.curseforge.com/v1/categories?gameId=432 is
    // the authoritative source if these ever need re-confirming.
    private const int ClassMods = 6;
    private const int ClassPlugins = 5;

    private readonly CurseForgeClient _client;
    private readonly DownloadService _downloader;
    private readonly CurseForgeSecretStore _apiKey;
    private readonly JsonFileStore<List<CurseForgeInstall>> _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<CurseForgeInstall>? _installs;

    public CurseForgeService(CurseForgeClient client, DownloadService downloader, CurseForgeSecretStore apiKey, SettingsHolder settings)
    {
        _client = client;
        _downloader = downloader;
        _apiKey = apiKey;
        _store = new JsonFileStore<List<CurseForgeInstall>>(settings.AppDataPath, "curseforge-installs.json");
    }

    /// <summary>
    /// (class id, mod loader type) for a server type, or a null class id for
    /// Vanilla, which has no plugin or mod system. CurseForge's modLoaderType
    /// is only meaningful for the Mods class — plugins have no loader filter
    /// of their own, they're implicitly Bukkit-family.
    /// </summary>
    private static (int? ClassId, int? ModLoaderType) LoaderInfo(ServerType type) => type switch
    {
        ServerType.Paper or ServerType.Purpur or ServerType.Spigot => (ClassPlugins, null),
        ServerType.Fabric => (ClassMods, 4),
        ServerType.Forge => (ClassMods, 1),
        ServerType.NeoForge => (ClassMods, 6),
        _ => (null, null),
    };

    private static string TargetFolder(ServerType type)
        => type is ServerType.Fabric or ServerType.Forge or ServerType.NeoForge ? "mods" : "plugins";

    private async Task<string> RequireApiKeyAsync()
        => await _apiKey.TryGetAsync()
           ?? throw new InvalidOperationException("No CurseForge API key is configured — add one in Settings first.");

    public async Task<CurseForgeSearchResult> SearchAsync(
        ServerProfile profile, string query, int offset, int limit, CancellationToken ct)
    {
        var (classId, modLoaderType) = LoaderInfo(profile.Type);
        if (classId is null) return new CurseForgeSearchResult([], 0);

        var apiKey = await RequireApiKeyAsync();
        // Many plugins keep working on versions their author never tagged, so plugins are
        // searched without a version; the file list sorts out compatibility.
        var gameVersion = classId == ClassPlugins ? null : profile.MinecraftVersion;
        return await _client.SearchAsync(apiKey, query, classId.Value, modLoaderType, gameVersion, offset, limit, ct);
    }

    /// <summary>
    /// Files to choose from, with VersionMatched false when none is tagged for the server's
    /// Minecraft version. A plugin then lists every version: many keep working long after their
    /// last tag, but only the user can decide that. A mod only goes as far as "26.4" for 26.4.1.
    /// </summary>
    public async Task<CurseForgeFileList> GetFilesAsync(ServerProfile profile, int modId, CancellationToken ct)
    {
        var apiKey = await RequireApiKeyAsync();
        var (files, exact) = await GetCompatibleFilesAsync(apiKey, profile, modId, ct);
        var isPlugin = LoaderInfo(profile.Type).ClassId == ClassPlugins;
        if (files.Count > 0) return new CurseForgeFileList(files, exact || isPlugin);
        if (!isPlugin || string.IsNullOrEmpty(profile.MinecraftVersion)) return new CurseForgeFileList([], true);

        return new CurseForgeFileList(await _client.GetModFilesAsync(apiKey, modId, null, null, ct), false);
    }

    /// <summary>
    /// Files tagged for the server's loader and Minecraft version, newest first. Falls back to
    /// "26.4" when nothing is tagged 26.4.1, which Exact reports.
    /// </summary>
    private async Task<(List<CurseForgeFile> Files, bool Exact)> GetCompatibleFilesAsync(
        string apiKey, ServerProfile profile, int modId, CancellationToken ct)
    {
        var (_, modLoaderType) = LoaderInfo(profile.Type);
        var files = await _client.GetModFilesAsync(apiKey, modId, modLoaderType, profile.MinecraftVersion, ct);
        if (files.Count > 0 || CurseForgeClient.WithoutPatch(profile.MinecraftVersion) is not { } shorter)
            return (files, true);
        return (await _client.GetModFilesAsync(apiKey, modId, modLoaderType, shorter, ct), false);
    }

    /// <summary>
    /// Every required dependency, including those of the dependencies themselves, that isn't
    /// installed yet. Missing holds the ones with no file for this server.
    /// </summary>
    private async Task<(List<CurseForgeFile> ToInstall, List<int> Missing)> ResolveDependenciesAsync(
        string apiKey, ServerSupervisor sup, CurseForgeFile file, CancellationToken ct)
    {
        var profile = sup.ActiveProfile!;
        var dir = Path.Combine(profile.WorkingDirectory, TargetFolder(profile.Type));
        var present = (await ListInstalledAsync(sup))
            .Where(i => File.Exists(Path.Combine(dir, i.FileName))).Select(i => i.ModId).ToHashSet();

        List<CurseForgeFile> toInstall = [];
        List<int> missing = [];
        HashSet<int> seen = [file.ModId];
        Queue<int> pending = new(RequiredBy(file));
        while (pending.TryDequeue(out var modId))
        {
            if (!seen.Add(modId)) continue;

            List<CurseForgeFile> files;
            try { files = (await GetCompatibleFilesAsync(apiKey, profile, modId, ct)).Files; }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { files = []; }

            if (files.Count == 0)
            {
                if (!present.Contains(modId)) missing.Add(modId);
                continue;
            }

            var pick = NewestFile.Pick(files, f => f.ReleaseType);
            // The same file may have come from Modrinth or by hand, which isn't tracked here.
            if (!present.Contains(modId) && !File.Exists(Path.Combine(dir, Path.GetFileName(pick.FileName)))) toInstall.Add(pick);
            foreach (var next in RequiredBy(pick)) pending.Enqueue(next);
        }
        return (toInstall, missing);

        static IEnumerable<int> RequiredBy(CurseForgeFile f)
            => f.Dependencies.Where(d => d.RelationType == "required").Select(d => d.ModId);
    }

    /// <summary>A dependency can point at a mod that has since been deleted.</summary>
    private async Task<string> NameOrIdAsync(string apiKey, int modId, CancellationToken ct)
    {
        try { return await _client.GetModNameAsync(apiKey, modId, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return $"CurseForge project {modId}"; }
    }

    public async Task<CurseForgeInstallResult> InstallAsync(
        ServerSupervisor sup, int modId, int fileId, bool includeDependencies, CancellationToken ct)
    {
        if (sup.LocalFileUnavailableReason is { } reason)
            throw new InvalidOperationException(reason);
        var profile = sup.ActiveProfile!;
        if (LoaderInfo(profile.Type).ClassId is null)
            throw new InvalidOperationException($"{profile.Type} has no plugin or mod system to install into.");

        var apiKey = await RequireApiKeyAsync();
        var file = await _client.GetFileAsync(apiKey, modId, fileId, ct);
        // Worked out before anything is written, so a failed lookup leaves the server untouched.
        var (toInstall, missing) = await ResolveDependenciesAsync(apiKey, sup, file, ct);

        if (toInstall.Count + missing.Count > 0 && !includeDependencies)
        {
            List<CurseForgeRequiredDependency> deps = [];
            foreach (var id in toInstall.Select(f => f.ModId).Concat(missing))
                deps.Add(new CurseForgeRequiredDependency(id, await NameOrIdAsync(apiKey, id, ct)));
            return new CurseForgeInstallResult(true, deps, [], []);
        }

        List<CurseForgeInstall> installed = [];
        List<string> warnings = [];
        var (primary, primaryWarning) = await InstallOneAsync(sup, apiKey, file, isDependency: false, ct);
        installed.Add(primary!);
        if (primaryWarning is not null) warnings.Add(primaryWarning);

        foreach (var dep in toInstall)
        {
            // The file the user asked for is in place by now, so a dependency that can't be
            // fetched is something to tell them about, not a failed install.
            try
            {
                var (depInstall, depWarning) = await InstallOneAsync(sup, apiKey, dep, isDependency: true, ct);
                if (depInstall is not null) installed.Add(depInstall);
                if (depWarning is not null) warnings.Add(depWarning);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                warnings.Add($"A required dependency was not installed: {ex.Message}");
            }
        }
        foreach (var id in missing)
            warnings.Add($"\"{await NameOrIdAsync(apiKey, id, ct)}\" is listed as required but has no file for this server, so it was not installed.");

        return new CurseForgeInstallResult(false, [], installed, warnings);
    }

    private async Task<(CurseForgeInstall? Install, string? Warning)> InstallOneAsync(
        ServerSupervisor sup, string apiKey, CurseForgeFile file, bool isDependency, CancellationToken ct)
    {
        var profile = sup.ActiveProfile!;
        var dir = Path.Combine(profile.WorkingDirectory, TargetFolder(profile.Type));
        var downloadUrl = file.DownloadUrl ?? await _client.ResolveDownloadUrlAsync(apiKey, file.ModId, file.Id, ct);
        if (downloadUrl is null)
            throw new InvalidOperationException(
                $"\"{file.FileName}\" can't be downloaded automatically — its author disabled third-party downloads. " +
                "Download it from the CurseForge website and upload it through the Files tab instead.");

        // Created only once a download is actually going to happen — creating
        // it earlier would leave a stray empty plugins/mods folder behind
        // every time a file with no resolvable download URL is rejected above.
        Directory.CreateDirectory(dir);

        // CurseForge-supplied, not user input, but it still flows into a
        // filesystem path — GetFileName strips any directory component defensively.
        var fileName = Path.GetFileName(file.FileName);

        // A re-install of this mod replaces the tracked entry (see TrackAsync
        // below) — look up what it's replacing before writing, so the writer can
        // clean up the old file when the new one has a different name.
        var previousFileName = (await LoadAsync())
            .FirstOrDefault(i => i.ServerId == sup.ServerId && i.ModId == file.ModId)?.FileName;
        var (written, warning) = await InstalledJarWriter.WriteAsync(
            _downloader, downloadUrl, dir, fileName, previousFileName, isDependency, ct);
        if (!written) return (null, null);

        var install = new CurseForgeInstall
        {
            ServerId = sup.ServerId,
            ModId = file.ModId,
            ModName = await _client.GetModNameAsync(apiKey, file.ModId, ct),
            FileId = file.Id,
            FileName = fileName,
            DisplayName = file.DisplayName,
            InstalledAt = DateTimeOffset.UtcNow,
        };
        await TrackAsync(install);
        return (install, warning);
    }

    public async Task<List<CurseForgeInstall>> ListInstalledAsync(ServerSupervisor sup)
        => [.. (await LoadAsync()).Where(i => i.ServerId == sup.ServerId)];

    /// <summary>
    /// Takes the profile, not a supervisor — CheckUpdatesAsync must work for a
    /// profile whose server has never been started this run, and a supervisor
    /// signature would deref sup.ActiveProfile! for LoaderInfo (the same NRE
    /// InstallAsync/RemoveAsync used to have). ServerSupervisor.ServerId is the
    /// profile id, so filtering by profile.Id is exactly what ListInstalledAsync
    /// does with a supervisor.
    /// </summary>
    public async Task<List<CurseForgeUpdateStatus>> CheckUpdatesAsync(ServerProfile profile, CancellationToken ct)
    {
        var installs = (await LoadAsync()).Where(i => i.ServerId == profile.Id).ToList();
        if (installs.Count == 0) return []; // no API key needed if nothing to check

        var apiKey = await RequireApiKeyAsync();

        List<CurseForgeUpdateStatus> result = [];
        // Sequential, not Task.WhenAll — CurseForge's per-key rate limits are
        // strict, and fanning out a large modpack in parallel is exactly the
        // shape that gets a key throttled.
        foreach (var install in installs)
        {
            try
            {
                var (files, _) = await GetCompatibleFilesAsync(apiKey, profile, install.ModId, ct);
                if (files.Count == 0)
                {
                    result.Add(new CurseForgeUpdateStatus(
                        install.ModId, install.FileId, install.FileName,
                        null, null, null, null,
                        false, "No published file is marked for this server's version."));
                    continue;
                }

                var latest = NewestFile.Pick(files, f => f.ReleaseType, f => f.Id == install.FileId);
                result.Add(new CurseForgeUpdateStatus(
                    install.ModId, install.FileId, install.FileName,
                    latest.Id, latest.DisplayName, latest.ReleaseType, latest.FileDate,
                    latest.Id != install.FileId, null));
            }
            catch (HttpRequestException ex)
            {
                // One mod failing to check (deleted, renamed) must not blank
                // the rest of the list.
                result.Add(new CurseForgeUpdateStatus(
                    install.ModId, install.FileId, install.FileName,
                    null, null, null, null,
                    false, $"Could not check: {ex.Message}"));
            }
        }
        return result;
    }

    public async Task<bool> RemoveAsync(ServerSupervisor sup, int modId)
    {
        var install = (await ListInstalledAsync(sup)).FirstOrDefault(i => i.ModId == modId);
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
            _installs!.RemoveAll(i => i.ServerId == sup.ServerId && i.ModId == modId);
            await _store.SaveAsync(_installs);
        }
        finally { _gate.Release(); }
        return true;
    }

    private async Task<List<CurseForgeInstall>> LoadAsync()
    {
        await _gate.WaitAsync();
        try { _installs ??= await _store.LoadAsync() ?? []; return _installs; }
        finally { _gate.Release(); }
    }

    private async Task TrackAsync(CurseForgeInstall install)
    {
        await _gate.WaitAsync();
        try
        {
            _installs ??= await _store.LoadAsync() ?? [];
            // A re-install of the same mod (an update, or retrying after a
            // failed dependency) replaces its own tracking entry rather than
            // appending a duplicate.
            _installs.RemoveAll(i => i.ServerId == install.ServerId && i.ModId == install.ModId);
            _installs.Add(install);
            await _store.SaveAsync(_installs);
        }
        finally { _gate.Release(); }
    }
}
