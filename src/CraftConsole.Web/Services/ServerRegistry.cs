using CraftConsole.Core.Models;
using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

/// <summary>
/// Owns one <see cref="ServerSupervisor"/> per profile that has ever been
/// started. A profile that has never been started has no entry — the profile
/// list (identity: name, mode) already comes from <see cref="ProfilesService"/>,
/// so nothing here needs to exist until there is live state to hold.
///
/// This is the DI singleton now; ServerSupervisor itself is not — see its own
/// doc comment.
/// </summary>
public sealed class ServerRegistry
{
    private readonly EventBroker _broker;
    private readonly SettingsHolder _settings;
    private readonly HttpClient _http;
    private readonly ILoggerFactory _loggerFactory;
    private readonly RconSecretStore _secrets;
    private readonly RunningServerDetector? _detector;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, ServerSupervisor> _supervisors = [];
    private bool _closing;

    /// <summary>Which server folders are being started from, backed up or restored into.</summary>
    public FolderReservations Folders { get; } = new();

    public UnfinishedRestores UnfinishedRestores { get; }

    /// <summary>
    /// Raised whenever a new supervisor is created — lets SchedulerService (and
    /// anything else that needs to observe every server's GameEvent) subscribe
    /// to servers that come into existence after it does, without polling.
    /// </summary>
    public event Action<ServerSupervisor>? SupervisorCreated;

    public ServerRegistry(
        EventBroker broker, SettingsHolder settings, HttpClient http,
        ILoggerFactory loggerFactory, RconSecretStore secrets, RunningServerDetector? detector = null)
    {
        _detector = detector;
        _broker = broker;
        _settings = settings;
        UnfinishedRestores = new UnfinishedRestores(settings.AppDataPath);
        _http = http;
        _loggerFactory = loggerFactory;
        _secrets = secrets;
    }

    /// <summary>Existing supervisor for this server, or a freshly created one — never null.</summary>
    public ServerSupervisor GetOrCreate(Guid serverId)
    {
        lock (_lock)
        {
            if (_supervisors.TryGetValue(serverId, out var existing)) return existing;

            var supervisor = new ServerSupervisor(
                serverId, _broker, _settings, _http, _loggerFactory.CreateLogger<ServerSupervisor>(), _secrets, FindRunning, Folders,
                UnfinishedRestores);
            // Requests are still served while the panel shuts down, and a server started now
            // would be missed by DisposeAllAsync.
            if (_closing) supervisor.Close();
            _supervisors[serverId] = supervisor;
            SupervisorCreated?.Invoke(supervisor);
            return supervisor;
        }
    }

    /// <summary>The server whose process this is, if any supervisor already has it.</summary>
    public ServerSupervisor? OwnerOf(int pid) => All().FirstOrDefault(s => s.ProcessId == pid);

    /// <summary>The server already running in a profile's folder, or null.</summary>
    private RunningServer? FindRunning(ServerProfile profile)
    {
        if (FolderOf(profile) is not { } folder) return null;

        // The detector can miss one: it has no working directory to go by on Windows.
        if (All().FirstOrDefault(s => s.ServerId != profile.Id && s.IsLiveIn(folder)) is { } other)
            throw new InvalidOperationException(
                $"The server in this folder is already running under the profile \"{other.ActiveProfile?.Name}\".");

        if (_detector is null) return null;
        if (_detector.FindIn(folder) is not { Problem: null } running) return null;

        if (OwnerOf(running.Process.Pid) is { } owner)
            throw new InvalidOperationException(
                $"The server in this folder is already running under the profile \"{owner.ActiveProfile?.Name}\".");
        return running;
    }

    /// <summary>A profile saved without a folder runs in its JAR's.</summary>
    internal static string? FolderOf(ServerProfile profile)
        => !string.IsNullOrWhiteSpace(profile.WorkingDirectory) ? profile.WorkingDirectory
            : Path.GetDirectoryName(profile.JarPath) is { Length: > 0 } jarFolder ? jarFolder
            : null;

    /// <summary>Null when this server has never been started — no live state to report.</summary>
    public ServerSupervisor? TryGet(Guid serverId)
    {
        lock (_lock) return _supervisors.GetValueOrDefault(serverId);
    }

    /// <summary>
    /// The name of a server that is up and running from this folder, a folder inside it or one
    /// around it. Includes servers the panel isn't connected to, where the system can show them.
    /// </summary>
    public string? RunningServerUsing(string folder)
    {
        var own = All().FirstOrDefault(s =>
            s.Status is not (ServerStatus.Stopped or ServerStatus.Crashed)
            && s.ActiveProfile is { Mode: ConnectionMode.Managed } profile
            && FolderOf(profile) is { } dir && RunningServerDetector.Overlap(dir, folder));

        return own?.ActiveProfile?.Name
            ?? _detector?.FindAll()
                .FirstOrDefault(s => s.WorkingDirectory is { } dir && RunningServerDetector.Overlap(dir, folder))?.Name;
    }

    /// <summary>Every server with live state — i.e. every one ever started, running or not.</summary>
    public List<ServerSupervisor> All()
    {
        lock (_lock) return [.. _supervisors.Values];
    }

    /// <summary>
    /// Stops and drops a server's supervisor — called when its profile is
    /// deleted. A no-op if it was never started, since there is nothing to
    /// dispose.
    /// </summary>
    public async Task RemoveAsync(Guid serverId)
    {
        ServerSupervisor? supervisor;
        lock (_lock)
        {
            if (!_supervisors.Remove(serverId, out supervisor)) return;
        }
        await supervisor.DisposeAsync();
    }

    /// <summary>
    /// Stops every managed server gracefully. Called on panel shutdown — a
    /// single supervisor's DisposeAsync already skips this for an RCON
    /// connection (see its own doc comment); this just does that for all of
    /// them rather than one.
    ///
    /// All at once: a server may need its whole stop timeout to save, and systemd gives
    /// the panel 120 seconds for all of them together.
    /// </summary>
    public async Task DisposeAllAsync()
    {
        List<ServerSupervisor> all;
        lock (_lock)
        {
            _closing = true;
            all = [.. _supervisors.Values];
        }
        foreach (var supervisor in all) supervisor.Close();

        // Task.Run so one server that is slow to take the command can't delay the others.
        await Task.WhenAll(all.Select(supervisor => Task.Run(async () =>
        {
            try { await supervisor.DisposeAsync(); }
            catch { /* best-effort graceful stop on shutdown, same as before */ }
        })));
    }
}
