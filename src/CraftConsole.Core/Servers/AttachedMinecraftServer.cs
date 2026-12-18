using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using CraftConsole.Core.Models;
using CraftConsole.Core.Process;
using CraftConsole.Core.Rcon;

namespace CraftConsole.Core.Servers;

/// <summary>
/// A local server that was already running when the panel found it — typically one an
/// earlier run of the panel launched and left behind. Output comes from its log file.
/// Commands go straight to its console input if that is still open (see
/// <see cref="ConsolePipe"/>), otherwise over RCON when that is on. Disposing only lets
/// go; nothing here ever kills the process.
/// </summary>
public sealed partial class AttachedMinecraftServer : IMinecraftServer
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(120);
    private const int SigTerm = 15;

    private readonly JavaProcess _process;
    private readonly TimeSpan _stopTimeout;
    private readonly ServerLogTail _tail;
    private readonly Subject<ConsoleEntry> _console = new();
    private readonly Subject<ServerStatus> _statusChanged = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _rconGate = new(1, 1);
    private readonly object _gate = new();

    private ServerStatus _status = ServerStatus.Stopped;
    private FileStream? _input;
    private RconClient? _rcon;
    private bool _rconWorks;
    private bool _sawStopping;
    private bool _ended;
    private Task _loop = Task.CompletedTask;
    private bool _disposed;

    public AttachedMinecraftServer(ServerProfile profile, RunningServer server, TimeSpan? stopTimeout = null)
    {
        Profile = profile;
        _process = server.Process;
        _stopTimeout = stopTimeout ?? DefaultStopTimeout;
        _tail = new ServerLogTail(server.Process, server.WorkingDirectory ?? profile.WorkingDirectory);
    }

    public ServerProfile Profile { get; }
    public int? MaxPlayers => null;
    public int? ExitCode => null; // only a parent process is told
    public IObservable<ConsoleEntry> ConsoleOutput => _console;
    public IObservable<ServerStatus> StatusChanged => _statusChanged;
    public DateTimeOffset StartedAt => _process.StartedAt;

    public ServerStatus Status { get { lock (_gate) return _status; } }

    public int? ProcessId
        => Status is ServerStatus.Stopped or ServerStatus.Crashed ? null : _process.Pid;

    public ServerCapabilities Capabilities
    {
        get
        {
            // Without commands a clean shutdown needs SIGTERM, which Windows has no equivalent of.
            var canSend = _input is not null || _rconWorks;
            var canStop = canSend || !OperatingSystem.IsWindows();
            return ServerCapabilities.Managed with
            {
                CanStop = canStop, CanRestart = canStop, CanSendCommands = canSend,
            };
        }
    }

    /// <summary>What the server logged before the panel attached.</summary>
    public IReadOnlyList<ConsoleEntry> History { get; private set; } = [];

    public async Task StartAsync(CancellationToken ct = default)
    {
        // Opened before the check: once open it can't turn into another process's input.
        _input = ConsolePipe.TryOpen(_process.Pid);
        if (!IsAlive())
        {
            DropInput();
            throw new InvalidOperationException("The server is no longer running.");
        }

        History = ParseHistory(_tail.ReadNew());
        await TryConnectRconAsync(ct);

        // "Done" missing from a log read from its beginning means it's still booting. After
        // ten minutes assume the line was lost instead, rather than show Starting forever.
        var booting = _tail is { HasSource: true, Truncated: false }
            && !History.Any(e => ServerEventParser.TryParse(e) is ServerReadyEvent)
            && DateTimeOffset.Now - _process.StartedAt < TimeSpan.FromMinutes(10);

        PublishStatus(booting ? ServerStatus.Starting : ServerStatus.Running);
        _loop = Task.Run(RunAsync, CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        ServerStatus before;
        lock (_gate) before = _status;
        if (before is not (ServerStatus.Running or ServerStatus.Starting)) return;

        PublishStatus(ServerStatus.Stopping);

        if (!await RequestStopAsync(ct))
        {
            Emit("The panel has no way to stop this server. Stop it from where it was started.",
                ConsoleEntryLevel.Error);
            PublishStatus(before);
            return;
        }

        try { await _exited.Task.WaitAsync(_stopTimeout, ct); }
        catch (TimeoutException)
        {
            Emit($"The server is still running {_stopTimeout.TotalSeconds:0} seconds after being asked to stop. " +
                 "It was not forced, to protect the world.", ConsoleEntryLevel.Error);
            PublishStatus(before);
        }
    }

    private async Task<bool> RequestStopAsync(CancellationToken ct)
    {
        if (_input is not null)
        {
            try
            {
                await ConsolePipe.WriteLineAsync(_input, "stop", ct);
                return true;
            }
            catch (IOException)
            {
                if (_sawStopping || !IsAlive()) return true;
            }
        }

        if (_rconWorks)
        {
            try
            {
                await ExecuteRconAsync("stop", ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The reply can be lost because the server is already shutting down.
                if (_sawStopping || !IsAlive()) return true;
            }
        }

        // Minecraft saves and shuts down cleanly on SIGTERM.
        return !OperatingSystem.IsWindows() && IsAlive() && Kill(_process.Pid, SigTerm) == 0;
    }

    public async Task<string?> SendCommandAsync(string command, CancellationToken ct = default)
    {
        try
        {
            if (_input is null) return await ExecuteRconAsync(command, ct);

            // A line break would be two commands; same last check as ServerProcessManager.
            if (!command.Contains('\n') && !command.Contains('\r'))
                await ConsolePipe.WriteLineAsync(_input, command, ct);
            return null; // the reply arrives through the log
        }
        catch (Exception ex) { return $"Command failed: {ex.Message}"; }
    }

    // ── RCON ──────────────────────────────────────────────────────────────

    /// <summary>Tries it rather than trusting the file, which may have been edited since the server read it.</summary>
    private async Task TryConnectRconAsync(CancellationToken ct)
    {
        if (_input is not null) return; // not needed
        if (!string.Equals(Property("enable-rcon"), "true", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            await _rconGate.WaitAsync(ct);
            try { await ConnectRconAsync(ct); }
            finally { _rconGate.Release(); }
            _rconWorks = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _rconWorks = false;
        }
    }

    private async Task<string> ExecuteRconAsync(string command, CancellationToken ct)
    {
        await _rconGate.WaitAsync(ct);
        try
        {
            if (_rcon is not { IsConnected: true }) await ConnectRconAsync(ct);
            return await _rcon!.ExecuteAsync(command, ct);
        }
        catch
        {
            await DropRconAsync(); // reconnect for the next command
            throw;
        }
        finally { _rconGate.Release(); }
    }

    private async Task ConnectRconAsync(CancellationToken ct)
    {
        await DropRconAsync();
        var password = Property("rcon.password");
        if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("RCON has no password set.");

        var host = Property("server-ip") is { Length: > 0 } ip and not "0.0.0.0" ? ip : "127.0.0.1";
        var port = int.TryParse(Property("rcon.port"), out var p) ? p : 25575;
        var client = new RconClient(host, port);
        try { await client.ConnectAsync(password, ct); }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
        _rcon = client;
    }

    private async Task DropRconAsync()
    {
        if (_rcon is { } old) await old.DisposeAsync();
        _rcon = null;
    }

    private void DropInput()
    {
        _input?.Dispose();
        _input = null;
    }

    private string? Property(string key) => ServerProperties.Read(Profile.WorkingDirectory, key);

    // ── Following the process ─────────────────────────────────────────────

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, _cts.Token);
                // Checked before reading, so the last lines of a server that exits are still shown.
                var alive = IsAlive();
                foreach (var line in _tail.ReadNew()) await HandleLineAsync(line);
                if (!alive) break;
            }
        }
        catch (OperationCanceledException) { return; } // detached

        // An exit code isn't available, so a crash is an exit the log doesn't explain.
        var expected = Status == ServerStatus.Stopping || _sawStopping || !_tail.HasSource;
        if (!expected) Emit("Server process exited unexpectedly.", ConsoleEntryLevel.Error);
        PublishStatus(expected ? ServerStatus.Stopped : ServerStatus.Crashed, final: true);
        _exited.TrySetResult();
    }

    private async Task HandleLineAsync(string line)
    {
        if (line.Length == 0) return;
        var entry = ConsoleOutputParser.Parse(line);
        if (StoppingLine().IsMatch(entry.Message)) _sawStopping = true;
        _console.OnNext(entry);

        if (Status == ServerStatus.Starting && ServerEventParser.TryParse(entry) is ServerReadyEvent)
        {
            await TryConnectRconAsync(_cts.Token); // opens only once the server is up
            PublishStatus(ServerStatus.Running);
        }
    }

    private bool IsAlive() => JavaProcessInspector.GetIdentity(_process.Pid) == _process.Identity;

    /// <summary>Log lines carry only a time of day; work back from now so none lands in the future.</summary>
    private static List<ConsoleEntry> ParseHistory(List<string> lines)
    {
        var now = DateTime.Now;
        var entries = new List<ConsoleEntry>(lines.Count);
        var last = now;
        foreach (var line in lines.Where(l => l.Length > 0))
        {
            if (LineTime().Match(line) is { Success: true } m && TimeSpan.TryParse(m.Groups[1].Value, out var time))
            {
                last = now.Date + time;
                if (last > now.AddMinutes(1)) last = last.AddDays(-1);
            }
            entries.Add(ConsoleOutputParser.Parse(line) with { Timestamp = new DateTimeOffset(last) });
        }
        return entries;
    }

    private void Emit(string message, ConsoleEntryLevel level)
        => _console.OnNext(new ConsoleEntry(DateTimeOffset.Now, message, message, level));

    private void PublishStatus(ServerStatus status, bool final = false)
    {
        lock (_gate)
        {
            // The process may exit just as a timed-out stop puts the old status back.
            if (_ended || _status == status) return;
            _ended = final;
            _status = status;
        }
        _statusChanged.OnNext(status);
    }

    [GeneratedRegex(@"^Stopping (the )?server\s*$")]
    private static partial Regex StoppingLine();

    [GeneratedRegex(@"^\[(\d{2}:\d{2}:\d{2})")]
    private static partial Regex LineTime();

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _cts.CancelAsync();
        try { await _loop; } catch { /* detaching regardless */ }
        _exited.TrySetResult(); // releases a StopAsync still waiting
        await DropRconAsync();
        DropInput();
        _tail.Dispose();
        _console.Dispose();
        _statusChanged.Dispose();
        _cts.Dispose();
    }
}
