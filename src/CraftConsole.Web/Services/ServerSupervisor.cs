using System.Text.Json;
using System.Text.RegularExpressions;
using CraftConsole.Core.Models;
using CraftConsole.Core.Players;
using CraftConsole.Core.Process;
using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

/// <summary>
/// Owns one server's running process and every piece of live state derived from
/// its console stream: the console ring buffer, online players, detected issues,
/// server version, and EULA state. All changes are fanned out to SSE clients
/// through the <see cref="EventBroker"/>, scoped to <see cref="ServerId"/>.
///
/// One instance exists per profile that has ever been started, owned by
/// <see cref="ServerRegistry"/> — this is no longer a DI singleton. ServerId is
/// the profile's own id, fixed for the supervisor's lifetime; ActiveProfile is
/// the latest snapshot of that profile as of the last StartAsync (null before
/// the first start), since profile fields can be edited between runs.
/// </summary>
public sealed partial class ServerSupervisor : IAsyncDisposable
{
    public Guid ServerId { get; }

    private readonly EventBroker _broker;
    private readonly SettingsHolder _settings;
    private readonly HttpClient _http;
    private readonly ILogger<ServerSupervisor> _log;
    private readonly RconSecretStore _secrets;
    private readonly Func<ServerProfile, RunningServer?>? _findRunning;

    private readonly object _lock = new();

    // Serialises the whole start path. The status guard and the _server assignment
    // used to sit outside any lock, so two concurrent POSTs to /api/server/start
    // could both pass the guard and launch a second JVM, orphaning the first.
    private readonly SemaphoreSlim _startGate = new(1, 1);

    private readonly List<ConsoleEntry> _console = [];
    private readonly List<Player> _players = [];
    private readonly List<IssueEntry> _issues = [];
    private readonly Dictionary<string, string> _geoCache = new();

    // Players the whitelist turned away, newest first, so the panel can offer to
    // add them. Bounded; a player drops off once they join successfully.
    public sealed record WhitelistRejection(string Username, DateTimeOffset At);
    private readonly List<WhitelistRejection> _whitelistRejections = [];
    internal const int MaxWhitelistRejections = 10;
    // The server logs each refusal twice ("Disconnecting …" then "… lost connection");
    // a repeat for the same name inside this window is the same attempt.
    private static readonly TimeSpan RejectionDedupWindow = TimeSpan.FromSeconds(10);
    private int _nextIssueId = 1;

    private IMinecraftServer? _server;
    private IDisposable? _consoleSub;
    private IDisposable? _statusSub;

    private string _serverVersion = "";

    /// <summary>What the running server logged, or else what its profile says.</summary>
    internal string MinecraftVersion
    {
        get { lock (_lock) return _serverVersion.Length > 0 ? _serverVersion : ActiveProfile?.MinecraftVersion ?? ""; }
    }
    private int _maxPlayers = 20;
    private DateTimeOffset? _startedAt;
    private bool _eulaRequired;

    // Callers of WaitForConsoleAsync, completed from AppendEntry when a line matches.
    private readonly List<(Func<ConsoleEntry, bool> Match, TaskCompletionSource<bool> Tcs)> _waiters = [];

    // Crash auto-restart state. _reachedRunning is per run, so a profile that never
    // boots (bad java path or jar) can't loop.
    private CancellationTokenSource? _restartCts;
    private bool _reachedRunning;
    private readonly List<DateTimeOffset> _crashTimes = [];
    private readonly object _restartLock = new();

    // Backoff per consecutive crash; settable so tests don't wait tens of seconds.
    internal TimeSpan[] RestartBackoff { get; set; } =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
    internal const int MaxCrashesInWindow = 3;
    internal static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(10);

    /// <summary>Raised for every parsed game event; consumed by the scheduler.</summary>
    public event Action<ServerEvent>? GameEvent;

    public ServerProfile? ActiveProfile { get; private set; }
    public ServerStatus Status => _server?.Status ?? ServerStatus.Stopped;
    public int? ProcessId => _server?.ProcessId;
    public DateTimeOffset? StartedAt => Status == ServerStatus.Running ? _startedAt : null;

    // Derived from the active profile rather than _server, so it is available
    // before a connection exists too — the UI needs to know a not-yet-started
    // RCON profile can't be restarted just as much as a connected one.
    // An attached server is the exception: what it allows depends on that process.
    public ServerCapabilities Capabilities =>
        IsAttached ? _server!.Capabilities
        : ActiveProfile?.Mode == ConnectionMode.Rcon ? ServerCapabilities.Rcon : ServerCapabilities.Managed;

    /// <summary>
    /// True while following a local server the panel did not launch. Once that stops,
    /// the profile is an ordinary managed one again and Start launches it normally.
    /// </summary>
    public bool IsAttached =>
        _server is AttachedMinecraftServer
        && Status is ServerStatus.Starting or ServerStatus.Running or ServerStatus.Stopping;

    /// <summary>
    /// Null when the active profile has a local server directory to read —
    /// otherwise the reason it doesn't, for endpoints that need to explain why
    /// (the config editor, plugins, ban/whitelist reads) rather than returning
    /// an empty result indistinguishable from "genuinely nothing there".
    /// </summary>
    public string? LocalFileUnavailableReason => ActiveProfile switch
    {
        null => "No server has been started yet.",
        { Mode: ConnectionMode.Rcon } =>
            "This server is connected over RCON, which has no access to its files — only a locally launched server does.",
        _ => null,
    };

    [GeneratedRegex(@"Starting minecraft server version (?<ver>[\d.]+)")]
    private static partial Regex VersionPattern();

    public ServerSupervisor(
        Guid serverId, EventBroker broker, SettingsHolder settings, HttpClient http, ILogger<ServerSupervisor> log,
        RconSecretStore secrets, Func<ServerProfile, RunningServer?>? findRunning = null,
        FolderReservations? folders = null, UnfinishedRestores? unfinishedRestores = null)
    {
        _unfinishedRestores = unfinishedRestores;
        _folders = folders ?? new FolderReservations();
        _findRunning = findRunning;
        ServerId = serverId;
        _broker = broker;
        _settings = settings;
        _http = http;
        _log = log;
        _secrets = secrets;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────

    private volatile bool _closed;
    private readonly FolderReservations _folders;
    private readonly UnfinishedRestores? _unfinishedRestores;

    /// <param name="acceptUnfinishedRestore">Start even though a restore into the folder never finished.</param>
    public Task StartAsync(
        ServerProfile profile, CancellationToken ct = default, bool acceptUnfinishedRestore = false)
    {
        // A manual start supersedes any auto-restart still waiting out its backoff.
        CancelPendingRestart();
        return StartCoreAsync(profile, ct, acceptUnfinishedRestore);
    }

    // The auto-restart calls this directly: StartAsync would cancel the very
    // restart that is invoking it.
    private async Task StartCoreAsync(
        ServerProfile profile, CancellationToken ct, bool acceptUnfinishedRestore = false)
    {
        await _startGate.WaitAsync(ct);
        try
        {
            // Without this a restart caught in its pause between stopping and starting would
            // launch a server after the panel stopped them all, leaving it with no owner.
            if (_closed)
                throw new InvalidOperationException("The panel is shutting down or this server was removed.");
            if (Status is ServerStatus.Running or ServerStatus.Starting)
                throw new InvalidOperationException("The server is already running.");
            // Its process still holds the world until it has finished saving.
            if (Status is ServerStatus.Stopping)
                throw new InvalidOperationException("The server is still stopping. Start it again once it has stopped.");

            // Held until the status says Starting, which is what a restore checks from then on.
            using var folder = LocalFolderOf(profile) is { } path ? _folders.Reserve(FolderUse.Start, path) : null;

            // Already running in this folder, left over from an earlier panel or started by
            // hand: take it on. A second copy would only fail on the world lock.
            var running = profile.Mode == ConnectionMode.Managed ? _findRunning?.Invoke(profile) : null;

            // One already running is still connected to: that is how it gets stopped.
            if (running is null && LocalFolderOf(profile) is { } worldFolder)
            {
                if (acceptUnfinishedRestore) _unfinishedRestores?.Accept(worldFolder);
                else _unfinishedRestores?.ThrowIfUnfinished(worldFolder);
            }

            await DisposeServerAsync();
            _reachedRunning = false;

            lock (_lock)
            {
                _players.Clear();
                _eulaRequired = false;
                _serverVersion = "";
            }

            // An already-running remote server has necessarily already accepted its
            // EULA and has its own real player cap; neither applies to a profile
            // with no local working directory to read server.properties/eula.txt from.
            _maxPlayers = profile.Mode == ConnectionMode.Managed ? ReadMaxPlayers(profile.WorkingDirectory) : 20;
            ActiveProfile = profile;

            if (profile.Mode == ConnectionMode.Managed && !IsEulaAccepted(profile.WorkingDirectory))
                lock (_lock) _eulaRequired = true;

            var server = running is not null
                ? new AttachedMinecraftServer(profile, running)
                : await CreateServerAsync(profile);
            _consoleSub = server.ConsoleOutput.Subscribe(OnConsoleEntry);
            _statusSub = server.StatusChanged.Subscribe(OnStatusChanged);
            _server = server;

            var opening = running is null
                ? $"— starting \"{profile.Name}\" —"
                : $"— \"{profile.Name}\" is already running (process {running.Process.Pid}), connecting to it —";
            var openingEntry = new ConsoleEntry(
                DateTimeOffset.Now, Raw: opening, Message: opening, Level: ConsoleEntryLevel.Input);
            AppendEntry(openingEntry);

            try
            {
                await server.StartAsync(ct);
                if (server is AttachedMinecraftServer attached) LoadHistory(attached.History, openingEntry);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Failed to start server process");
                await DisposeServerAsync();
                AppendEntry(new ConsoleEntry(
                    DateTimeOffset.Now,
                    Raw: $"Failed to start: {ex.Message}",
                    Message: $"Failed to start: {ex.Message}",
                    Level: ConsoleEntryLevel.Error));
                PublishStatus();
                throw new InvalidOperationException($"Failed to start the server: {ex.Message}", ex);
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// Catches up on a server that was running before the panel attached. Kept out of the
    /// live pipeline: replaying old joins, crashes and chat there would fire scheduled
    /// tasks and raise issues for things that happened hours ago.
    /// </summary>
    private void LoadHistory(IReadOnlyList<ConsoleEntry> history, ConsoleEntry before)
    {
        var online = new Dictionary<string, Player>();
        var version = "";
        foreach (var entry in history)
        {
            if (VersionPattern().Match(entry.Message) is { Success: true } vm) version = vm.Groups["ver"].Value;
            switch (ServerEventParser.TryParse(entry))
            {
                case PlayerJoinedEvent { Player: var joined }:
                    // Logged as two lines, only one of which has the address.
                    var known = online.GetValueOrDefault(joined.Username);
                    online[joined.Username] = new Player
                    {
                        Username = joined.Username,
                        IpAddress = joined.IpAddress ?? known?.IpAddress,
                        JoinedAt = known?.JoinedAt ?? entry.Timestamp,
                    };
                    break;
                case PlayerLeftEvent left:
                    online.Remove(left.Username);
                    break;
            }
        }

        lock (_lock)
        {
            _serverVersion = version;
            // Output may already be arriving live; history goes ahead of it.
            _console.InsertRange(Math.Max(0, _console.IndexOf(before)), history);
            var max = Math.Max(100, _settings.Current.MaxConsoleLines);
            if (_console.Count > max) _console.RemoveRange(0, _console.Count - max);
        }
        foreach (var player in online.Values) HandleGameEvent(new PlayerJoinedEvent(player));

        // One nudge to re-read the console, rather than thousands of line events that
        // would overflow each client's queue.
        _broker.Publish("console-history", ServerId, new { });
        PublishStatus();
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        CancelPendingRestart();
        if (_server is null) return;
        await _server.StopAsync(ct);
    }

    public async Task RestartAsync(CancellationToken ct = default)
    {
        var profile = ActiveProfile ?? throw new InvalidOperationException("No server has been started yet.");

        if (!Capabilities.CanRestart)
            throw new InvalidOperationException(
                IsAttached
                    ? "The panel didn't start this server and has no way to stop it, so it can't restart it."
                    : "This server is connected over RCON and can't be restarted from here — " +
                      "the panel doesn't own the process, only the server itself can bring it back.");

        await StopAsync(ct);

        // Registered like an auto-restart, so a stop or start in the meantime calls it off.
        var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_restartLock)
        {
            _restartCts?.Cancel();
            _restartCts?.Dispose();
            _restartCts = pending;
        }
        try { await StartLaterAsync(profile, TimeSpan.FromSeconds(3), pending); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The restart was called off by a later start or stop.");
        }
    }

    private static string? LocalFolderOf(ServerProfile profile)
        => profile.Mode == ConnectionMode.Managed ? ServerRegistry.FolderOf(profile) : null;

    /// <summary>
    /// Starts after a pause, and after any restore into the folder: nobody is there to try
    /// again. Waits outside the start gate, so a manual start, a stop or the panel closing
    /// isn't held up. <paramref name="pending"/> is the current <see cref="_restartCts"/>.
    /// </summary>
    private async Task StartLaterAsync(ServerProfile profile, TimeSpan delay, CancellationTokenSource pending)
    {
        // Read up front: whoever cancels also disposes the source.
        var token = pending.Token;
        try
        {
            await Task.Delay(delay, token);
            while (true)
            {
                if (LocalFolderOf(profile) is { } folder && _folders.IsBeingRestored(folder))
                {
                    const string notice = "A backup is being restored into this folder — starting once it has finished";
                    AppendEntry(new ConsoleEntry(DateTimeOffset.Now, Raw: notice, Message: notice, Level: ConsoleEntryLevel.Warn));
                    await _folders.WaitForRestoreAsync(folder, token);
                }

                lock (_restartLock)
                    if (!ReferenceEquals(_restartCts, pending)) throw new OperationCanceledException();

                try
                {
                    await StartCoreAsync(profile, CancellationToken.None);
                    return;
                }
                catch (FolderBusyException) { /* another restore got in first */ }
            }
        }
        finally
        {
            lock (_restartLock)
                if (ReferenceEquals(_restartCts, pending))
                {
                    _restartCts = null;
                    pending.Dispose();
                }
        }
    }

    /// <summary>
    /// Completes true when a console line matching <paramref name="match"/> is
    /// appended, false on timeout or cancellation. The waiter is registered before
    /// this returns (not lazily), so a caller can register, then send the command
    /// whose reply it wants, without a race.
    /// </summary>
    public Task<bool> WaitForConsoleAsync(
        Func<ConsoleEntry, bool> match, TimeSpan timeout, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = (match, tcs);
        lock (_lock) _waiters.Add(waiter);

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        timeoutCts.Token.Register(() =>
        {
            lock (_lock) _waiters.Remove(waiter);
            tcs.TrySetResult(false);
        });

        return tcs.Task.ContinueWith(t =>
        {
            timeoutCts.Dispose();
            return t.Result;
        }, TaskScheduler.Default);
    }

    public async Task SendCommandAsync(string command, CancellationToken ct = default)
    {
        var cmd = command?.Trim() ?? ""; // a request body can leave it out
        if (cmd.Length == 0) return;

        // A line break here would let one call write two lines to the child's
        // stdin — i.e. two Minecraft console commands. Every caller is expected
        // to send one command; reject rather than silently splitting or joining.
        if (cmd.Contains('\n') || cmd.Contains('\r'))
        {
            AppendEntry(new ConsoleEntry(
                DateTimeOffset.Now, Raw: "Command rejected: line breaks are not allowed.",
                Message: "Command rejected: line breaks are not allowed.", Level: ConsoleEntryLevel.Error));
            return;
        }

        AppendEntry(new ConsoleEntry(
            DateTimeOffset.Now, Raw: $"> {cmd}", Message: $"> {cmd}", Level: ConsoleEntryLevel.Input));

        if (_server is null || Status is not (ServerStatus.Running or ServerStatus.Starting))
        {
            AppendEntry(new ConsoleEntry(
                DateTimeOffset.Now, Raw: "No server running.", Message: "No server running.",
                Level: ConsoleEntryLevel.Error));
            return;
        }

        if (!Capabilities.CanSendCommands)
        {
            AppendEntry(new ConsoleEntry(
                DateTimeOffset.Now, Raw: NoCommandsReason, Message: NoCommandsReason, Level: ConsoleEntryLevel.Warn));
            return;
        }

        var reply = await _server.SendCommandAsync(cmd.StartsWith('/') ? cmd[1..] : cmd, ct);

        // A managed process's reply arrives later through ConsoleOutput and lands
        // via OnConsoleEntry there — only append here when the transport (RCON)
        // handed the reply back synchronously, or it would show up twice.
        if (!string.IsNullOrWhiteSpace(reply))
        {
            foreach (var line in reply.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                OnConsoleEntry(new ConsoleEntry(DateTimeOffset.Now, Raw: line, Message: line, Level: ConsoleEntryLevel.Info));
        }
    }

    public const string NoCommandsReason =
        "This server's command input isn't open to the panel, so it can't receive commands. " +
        "They work once it has been started from this panel.";

    public async Task AcceptEulaAsync(CancellationToken ct = default)
    {
        var profile = ActiveProfile ?? throw new InvalidOperationException("No server has been started yet.");
        if (profile.Mode != ConnectionMode.Managed)
            throw new InvalidOperationException("Only a managed server has a local eula.txt to accept.");

        var eulaPath = Path.Combine(profile.WorkingDirectory, "eula.txt");

        try
        {
            // Rewrite only the eula= line so Mojang's boilerplate and the EULA link
            // survive; the previous version replaced the whole file.
            string[] lines = File.Exists(eulaPath)
                ? await File.ReadAllLinesAsync(eulaPath, ct)
                : [
                    "#By changing the setting below to TRUE you are indicating your agreement to our EULA (https://aka.ms/MinecraftEULA).",
                  ];

            var rewritten = false;
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].TrimStart().StartsWith("eula=", StringComparison.OrdinalIgnoreCase)) continue;
                lines[i] = "eula=true";
                rewritten = true;
                break;
            }

            if (!rewritten)
                lines = [.. lines, $"#Accepted via CraftConsole {DateTimeOffset.Now:u}", "eula=true"];

            await File.WriteAllLinesAsync(eulaPath, lines, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Previously this propagated as an unhandled 500.
            _log.LogError(ex, "Could not write eula.txt at {Path}", eulaPath);
            throw new InvalidOperationException(
                $"Could not write eula.txt in \"{profile.WorkingDirectory}\": {ex.Message}", ex);
        }

        lock (_lock) _eulaRequired = false;
        PublishStatus();
    }

    /// <summary>Reads eula.txt directly. Absent or eula=false both mean "not accepted".</summary>
    private static bool IsEulaAccepted(string workingDirectory)
    {
        try
        {
            var path = Path.Combine(workingDirectory, "eula.txt");
            if (!File.Exists(path)) return false;

            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith("eula=", StringComparison.OrdinalIgnoreCase)) continue;
                return trimmed["eula=".Length..].Trim()
                    .Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { /* unreadable — treat as not accepted */ }

        return false;
    }

    // ── Snapshots for REST endpoints ──────────────────────────────────────

    public object StatusSnapshot()
    {
        lock (_lock)
        {
            return new
            {
                Status,
                Version = _serverVersion,
                StartedAt,
                UptimeSeconds = StartedAt is { } s ? (long?)(DateTimeOffset.UtcNow - s).TotalSeconds : null,
                PlayerCount = _players.Count,
                // RCON learns the real cap from polling `list`; before the first
                // successful poll (or for a managed server, always) this falls back
                // to the file-derived value set in StartAsync.
                MaxPlayers = _server?.MaxPlayers ?? _maxPlayers,
                EulaRequired = _eulaRequired,
                Profile = ActiveProfile,
                Capabilities,
                Attached = IsAttached,
            };
        }
    }

    public List<ConsoleEntry> ConsoleSnapshot()
    {
        lock (_lock) return [.. _console];
    }

    public void ClearConsole()
    {
        lock (_lock) _console.Clear();
        _broker.Publish("console-cleared", ServerId, new { });
    }

    public List<object> PlayersSnapshot()
    {
        lock (_lock) return [.. _players.Select(PlayerDto)];
    }

    public List<WhitelistRejection> WhitelistRejectionsSnapshot()
    {
        lock (_lock) return [.. _whitelistRejections];
    }

    public List<IssueEntry> IssuesSnapshot()
    {
        lock (_lock) return [.. _issues];
    }

    public void ClearIssues()
    {
        lock (_lock)
        {
            _issues.Clear();
            _nextIssueId = 1;
        }
        _broker.Publish("issues-cleared", ServerId, new { });
    }

    /// <summary>Development helper: push a raw line through the same pipeline as real output.</summary>
    public void SimulateOutput(string rawLine) => OnConsoleEntry(ConsoleOutputParser.Parse(rawLine));

    // ── Console pipeline ──────────────────────────────────────────────────

    private void OnConsoleEntry(ConsoleEntry entry)
    {
        AppendEntry(entry);

        if (VersionPattern().Match(entry.Message) is { Success: true } vm)
        {
            lock (_lock) _serverVersion = vm.Groups["ver"].Value;
            PublishStatus();
        }

        // Only trust the server's own output, never a player's. This matched any line,
        // so "<Steve> we should agree to the EULA" in chat raised the banner — and the
        // dev simulate endpoint could too. Chat and panel-echoed input are excluded,
        // and the claim is corroborated against eula.txt on disk.
        if (entry.Level is not ConsoleEntryLevel.Input
            && ServerEventParser.TryParse(entry) is not PlayerChatEvent
            && entry.Message.Contains("agree to the EULA", StringComparison.OrdinalIgnoreCase)
            && ActiveProfile is { } eulaProfile
            && !IsEulaAccepted(eulaProfile.WorkingDirectory))
        {
            lock (_lock) _eulaRequired = true;
            PublishStatus();
        }

        if (ClassifyIssue(entry) is { } issueType)
        {
            IssueEntry issue;
            lock (_lock)
            {
                issue = new IssueEntry
                {
                    Id = _nextIssueId++,
                    Type = issueType,
                    Timestamp = entry.Timestamp,
                    Message = entry.Message,
                };
                _issues.Add(issue);
                if (_issues.Count > 500) _issues.RemoveAt(0);
            }
            _broker.Publish("issue", ServerId, issue);
        }

        if (ServerEventParser.TryParse(entry) is { } evt)
        {
            HandleGameEvent(evt);
            GameEvent?.Invoke(evt);
        }
    }

    private void AppendEntry(ConsoleEntry entry)
    {
        List<(Func<ConsoleEntry, bool> Match, TaskCompletionSource<bool> Tcs)>? matched = null;
        lock (_lock)
        {
            _console.Add(entry);
            var max = Math.Max(100, _settings.Current.MaxConsoleLines);
            if (_console.Count > max)
                _console.RemoveRange(0, _console.Count - max);

            // Panel-echoed input ("> save-all") must never satisfy a waiter that is
            // looking for the server's reply.
            if (entry.Level is not ConsoleEntryLevel.Input && _waiters.Count > 0)
            {
                matched = _waiters.Where(w => w.Match(entry)).ToList();
                foreach (var w in matched) _waiters.Remove(w);
            }
        }
        _broker.Publish("console", ServerId, entry);
        if (matched is not null)
            foreach (var w in matched) w.Tcs.TrySetResult(true);
    }

    private void HandleGameEvent(ServerEvent evt)
    {
        switch (evt)
        {
            case PlayerJoinedEvent joined:
                Player? geoTarget = null;
                lock (_lock)
                {
                    var existing = _players.FirstOrDefault(p => p.Username == joined.Player.Username);
                    if (existing is not null)
                    {
                        // "logged in" may arrive after "joined the game" — patch IP if now known
                        if (existing.IpAddress is null && joined.Player.IpAddress is not null)
                        {
                            existing.IpAddress = joined.Player.IpAddress;
                            geoTarget = existing;
                        }
                    }
                    else
                    {
                        _players.Add(joined.Player);
                        if (_players.Count > 500) _players.RemoveAt(0);
                        geoTarget = joined.Player;
                    }

                    // They got in, so they're no longer a whitelist candidate.
                    _whitelistRejections.RemoveAll(r =>
                        string.Equals(r.Username, joined.Player.Username, StringComparison.OrdinalIgnoreCase));
                }
                if (geoTarget is not null) _ = ResolveLocationAsync(geoTarget);
                PublishPlayers();
                break;

            case PlayerLeftEvent left:
                lock (_lock)
                {
                    var player = _players.FirstOrDefault(p => p.Username == left.Username);
                    if (player is not null)
                    {
                        player.LastSeen = DateTimeOffset.UtcNow;
                        _players.Remove(player);
                    }
                }
                PublishPlayers();
                break;

            case PlayerNotWhitelistedEvent rejected:
                WhitelistRejection? fresh = null;
                lock (_lock)
                {
                    var now = DateTimeOffset.UtcNow;
                    var previous = _whitelistRejections.FirstOrDefault(r =>
                        string.Equals(r.Username, rejected.Username, StringComparison.OrdinalIgnoreCase));
                    var isRepeat = previous is not null && now - previous.At < RejectionDedupWindow;
                    if (!isRepeat)
                    {
                        if (previous is not null) _whitelistRejections.Remove(previous);
                        fresh = new WhitelistRejection(rejected.Username, now);
                        _whitelistRejections.Insert(0, fresh);
                        if (_whitelistRejections.Count > MaxWhitelistRejections)
                            _whitelistRejections.RemoveAt(_whitelistRejections.Count - 1);
                    }
                }
                if (fresh is not null)
                    _broker.Publish("whitelist-rejected", ServerId, fresh);
                break;
        }
    }

    private void OnStatusChanged(ServerStatus status)
    {
        if (status == ServerStatus.Running)
        {
            _startedAt = (_server as AttachedMinecraftServer)?.StartedAt ?? DateTimeOffset.UtcNow;
            _reachedRunning = true;
            // It would have exited by now if it needed one; versions before 1.7.10 don't.
            lock (_lock) _eulaRequired = false;
        }

        if (status is ServerStatus.Stopped or ServerStatus.Crashed)
        {
            lock (_lock) _players.Clear();
            PublishPlayers();
        }

        PublishStatus();

        if (status == ServerStatus.Crashed)
            ScheduleAutoRestart();
    }

    // ── Crash auto-restart ────────────────────────────────────────────────

    private void CancelPendingRestart()
    {
        CancellationTokenSource? cts;
        lock (_restartLock)
        {
            cts = _restartCts;
            _restartCts = null;
        }
        if (cts is null) return;
        try { cts.Cancel(); } finally { cts.Dispose(); }
    }

    private void ScheduleAutoRestart()
    {
        var profile = ActiveProfile;
        if (profile is not { Mode: ConnectionMode.Managed, AutoRestartOnCrash: true } || !_reachedRunning)
            return;

        var now = DateTimeOffset.UtcNow;
        int attempt;
        bool giveUp;
        TimeSpan delay = default;
        CancellationTokenSource? cts = null;
        lock (_restartLock)
        {
            _crashTimes.RemoveAll(t => now - t > CrashWindow);
            _crashTimes.Add(now);
            attempt = _crashTimes.Count;
            giveUp = attempt >= MaxCrashesInWindow;

            if (giveUp)
            {
                _crashTimes.Clear();
            }
            else
            {
                var schedule = RestartBackoff;
                delay = schedule[Math.Min(attempt - 1, schedule.Length - 1)];
                _restartCts?.Cancel();
                _restartCts?.Dispose();
                cts = _restartCts = new CancellationTokenSource();
            }
        }

        if (giveUp)
        {
            // An Error line becomes an issue automatically, so this is surfaced too.
            var stopped = $"Auto-restart stopped after {MaxCrashesInWindow} crashes in {(int)CrashWindow.TotalMinutes} minutes";
            AppendEntry(new ConsoleEntry(DateTimeOffset.Now, Raw: stopped, Message: stopped, Level: ConsoleEntryLevel.Error));
            return;
        }

        var seconds = (int)Math.Ceiling(delay.TotalSeconds);
        var notice = $"Server crashed — restarting in {seconds}s (attempt {attempt})";
        _broker.Publish("auto-restart", ServerId, new { attempt, delaySeconds = seconds });
        AppendEntry(new ConsoleEntry(DateTimeOffset.Now, Raw: notice, Message: notice, Level: ConsoleEntryLevel.Warn));
        _ = RunAutoRestartAsync(profile, delay, cts!);
    }

    private async Task RunAutoRestartAsync(ServerProfile profile, TimeSpan delay, CancellationTokenSource cts)
    {
        try { await StartLaterAsync(profile, delay, cts); }
        catch (OperationCanceledException) { /* superseded by a manual start/stop */ }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Auto-restart failed to start the server");
            var failed = $"Auto-restart failed: {ex.Message}";
            AppendEntry(new ConsoleEntry(DateTimeOffset.Now, Raw: failed, Message: failed, Level: ConsoleEntryLevel.Error));
        }
    }

    private void PublishStatus() => _broker.Publish("status", ServerId, StatusSnapshot());
    private void PublishPlayers() => _broker.Publish("players", ServerId, new { Players = PlayersSnapshot() });

    private object PlayerDto(Player p) => new
    {
        p.Username,
        p.IpAddress,
        p.JoinedAt,
        p.Location,
        ColorHex = UsernameColor.GetHex(p.Username),
    };

    private static IssueType? ClassifyIssue(ConsoleEntry entry) => entry.Level switch
    {
        ConsoleEntryLevel.Warn => IssueType.Warning,
        ConsoleEntryLevel.Error => IssueType.Severe,
        ConsoleEntryLevel.Info when entry.Message.Contains("Can't keep up") => IssueType.Warning,
        ConsoleEntryLevel.Info when entry.Message.Contains("overloaded") => IssueType.Warning,
        ConsoleEntryLevel.Info when entry.Message.Contains("Exception") => IssueType.Severe,
        _ => null,
    };

    // ── Geo lookup (ipinfo.io, best-effort) ───────────────────────────────

    private async Task ResolveLocationAsync(Player player)
    {
        var ip = player.IpAddress;
        if (ip is null) return;

        if (IsPrivateAddress(ip))
        {
            player.Location = "Local network";
            PublishPlayers();
            return;
        }

        lock (_lock)
        {
            if (_geoCache.TryGetValue(ip, out var cached))
            {
                player.Location = cached;
                return;
            }
        }

        try
        {
            var json = await _http.GetStringAsync($"https://ipinfo.io/{ip}/json");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var city = root.TryGetProperty("city", out var c) ? c.GetString() : null;
            var region = root.TryGetProperty("region", out var r) ? r.GetString() : null;
            var country = root.TryGetProperty("country", out var n) ? n.GetString() : null;
            var parts = new[] { city, region, country }.Where(s => !string.IsNullOrEmpty(s));
            var location = string.Join(", ", parts) is { Length: > 0 } loc ? loc : "—";

            lock (_lock) _geoCache[ip] = location;
            player.Location = location;
            PublishPlayers();
        }
        catch { /* network unavailable — location stays unknown */ }
    }

    internal static bool IsPrivateAddress(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var addr)) return false;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();

        var b = addr.GetAddressBytes();
        if (b.Length == 4)
            return b[0] is 127 or 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);   // CGNAT 100.64/10

        return System.Net.IPAddress.IsLoopback(addr)
            || (b[0] == 0xfe && (b[1] & 0xc0) == 0x80)           // fe80::/10 link-local
            || (b[0] & 0xfe) == 0xfc;                            // fc00::/7 unique-local
    }

    // ── Server construction ─────────────────────────────────────────────────

    private async Task<IMinecraftServer> CreateServerAsync(ServerProfile profile)
    {
        switch (profile.Mode)
        {
            case ConnectionMode.Managed:
                return new ServerProcessManager(profile);

            case ConnectionMode.Rcon:
                var password = await _secrets.TryGetAsync(profile.Id)
                    ?? throw new InvalidOperationException(
                        "No RCON password is set for this profile — set one in the profile editor first.");
                return new RconMinecraftServer(profile, password);

            default:
                throw new NotSupportedException($"Unknown connection mode: {profile.Mode}");
        }
    }

    // ── server.properties helpers ─────────────────────────────────────────

    private static int ReadMaxPlayers(string workingDirectory)
        => int.TryParse(ServerProperties.Read(workingDirectory, "max-players"), out var max) && max > 0 ? max : 20;

    // ── Disposal ──────────────────────────────────────────────────────────

    private async Task DisposeServerAsync()
    {
        _consoleSub?.Dispose();
        _statusSub?.Dispose();
        _consoleSub = null;
        _statusSub = null;

        if (_server is not null)
        {
            await _server.DisposeAsync();
            _server = null;
        }
    }

    /// <summary>Whether a server on this machine is up, starting or still saving in this folder.</summary>
    internal bool IsLiveIn(string folder)
        => Status is not (ServerStatus.Stopped or ServerStatus.Crashed)
            && ActiveProfile is { Mode: ConnectionMode.Managed } profile
            && ServerRegistry.FolderOf(profile) is { } own
            && RunningServerDetector.SameDirectory(own, folder);

    /// <summary>Refuses every later start, including a restart already under way.</summary>
    internal void Close() => _closed = true;

    public async ValueTask DisposeAsync()
    {
        Close();
        CancelPendingRestart();

        // A start that got in first finishes launching, so there is a process here to stop.
        // Bounded because one connecting to an unreachable RCON host can take a while.
        var entered = await _startGate.WaitAsync(TimeSpan.FromSeconds(10));
        try { await StopAndDisposeServerAsync(); }
        finally { if (entered) _startGate.Release(); }
    }

    private async Task StopAndDisposeServerAsync()
    {
        // Only a managed process this panel launched is the panel's to shut down. Auto-stopping here
        // would be wrong for RCON — it would shut down someone else's running
        // server as a side effect of the panel itself closing, or of the operator
        // simply switching to a different profile (StartAsync routes through
        // DisposeServerAsync below for that too).
        // An attached one is left running too: it outlived one panel already.
        if (ActiveProfile?.Mode == ConnectionMode.Managed && !IsAttached
            && Status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
        {
            try { await StopAsync(); }
            catch { /* best-effort graceful stop on shutdown */ }
        }
        await DisposeServerAsync();
    }
}
