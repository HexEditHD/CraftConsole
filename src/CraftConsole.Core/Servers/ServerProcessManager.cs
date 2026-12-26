using System.Diagnostics;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CraftConsole.Core.Models;
using CraftConsole.Core.Process;

namespace CraftConsole.Core.Servers;

public sealed class ServerProcessManager : IMinecraftServer
{
    /// <summary>
    /// How long a graceful "stop" is given before the process is terminated. Terminating it
    /// mid-save loses data, so this is generous, but with the grace period below it has to
    /// stay under the service's TimeoutStopSec (120).
    /// </summary>
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(90);

    public static readonly TimeSpan KillGracePeriod = TimeSpan.FromSeconds(10);

    private readonly Subject<ConsoleEntry> _consoleSubject = new();
    private readonly Subject<ServerStatus> _statusSubject = new();
    private readonly TimeSpan _stopTimeout;

    // Guards _process, _status and _exitCode. Subjects are always published to
    // outside the lock — a subscriber calling back in would otherwise deadlock.
    private readonly object _gate = new();

    private System.Diagnostics.Process? _process;

    // Completed once the exit has been handled. Awaited instead of Process.WaitForExitAsync,
    // which never returns if a new start disposes the process in the meantime.
    private TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ServerStatus _status = ServerStatus.Stopped;
    private int? _exitCode;
    private bool _disposed;

    public ServerProfile Profile { get; }

    public ServerStatus Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>Exit code of the most recent run; null while running or if it could not be read.</summary>
    public int? ExitCode
    {
        get { lock (_gate) return _exitCode; }
    }

    public int? ProcessId
    {
        get
        {
            lock (_gate)
            {
                try { return _process?.HasExited == false ? _process.Id : null; }
                catch { return null; }
            }
        }
    }

    public ServerCapabilities Capabilities => ServerCapabilities.Managed;

    // ServerSupervisor already tracks this for a managed process by reading
    // server.properties directly; nothing here to add to that.
    public int? MaxPlayers => null;

    public IObservable<ConsoleEntry> ConsoleOutput => _consoleSubject.AsObservable();
    public IObservable<ServerStatus> StatusChanged => _statusSubject.AsObservable();

    public ServerProcessManager(ServerProfile profile, TimeSpan? stopTimeout = null)
    {
        Profile = profile;
        _stopTimeout = stopTimeout ?? DefaultStopTimeout;
    }

    // ── Start ─────────────────────────────────────────────────────────────

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_status is ServerStatus.Running or ServerStatus.Starting or ServerStatus.Stopping)
                return Task.CompletedTask;
            _status = ServerStatus.Starting;

            // The previous run's handle is kept alive past its Exited event so a
            // concurrent StopAsync can still await it; release it now instead.
            _process?.Dispose();
            _process = null;
            _exitCode = null;
        }

        _statusSubject.OnNext(ServerStatus.Starting);

        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var process = new System.Diagnostics.Process
        {
            StartInfo = BuildStartInfo(),
            EnableRaisingEvents = true,
        };
        process.OutputDataReceived += OnStandardOutput;
        process.ErrorDataReceived += OnStandardError;
        process.Exited += (sender, e) =>
        {
            try { OnProcessExited(sender, e); }
            finally { exited.TrySetResult(); }
        };

        // Assigned before Start so a process that dies immediately still matches
        // the identity check in OnProcessExited.
        lock (_gate)
        {
            _process = process;
            _exited = exited;
        }

        try
        {
            ConsolePipe.Start(process); // so a later panel can still send commands
            process.StandardInput.AutoFlush = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            // Without this the status stayed at Starting forever, wedging the
            // manager: both StartAsync and StopAsync would then early-return.
            lock (_gate) _process = null;
            exited.TrySetResult();
            process.Dispose();

            Emit($"Failed to launch \"{Profile.JavaPath}\": {ex.Message}", ConsoleEntryLevel.Error);
            PublishStatus(ServerStatus.Crashed);

            throw new InvalidOperationException(
                $"Could not start the server process using \"{Profile.JavaPath}\": {ex.Message}", ex);
        }

        // Asked to stop while it was still launching, before there was anything to tell.
        return Status == ServerStatus.Stopping ? SendCommandAsync("stop", ct) : Task.CompletedTask;
    }

    // ── Stop ──────────────────────────────────────────────────────────────

    public async Task StopAsync(CancellationToken ct = default)
    {
        System.Diagnostics.Process? process;
        Task exited;
        bool alreadyStopping;

        lock (_gate)
        {
            alreadyStopping = _status == ServerStatus.Stopping;

            // Starting is included deliberately: a server that never reached Running
            // — still generating a world, or halted at the EULA prompt — was
            // previously unstoppable, and the orphaned JVM outlived the panel.
            if (!alreadyStopping && _status is not (ServerStatus.Running or ServerStatus.Starting))
                return;

            // Decided and set together: a crash or "Done" landing in between would otherwise be
            // overwritten, or overwrite this.
            _status = ServerStatus.Stopping;
            process = _process;
            exited = _exited.Task;
        }

        // Someone else asked first. Wait with them: a caller that goes on to restart, or to
        // close the panel, must not do so while the world is still being saved.
        if (alreadyStopping)
        {
            if (process is not null)
                await WaitForExitAsync(exited, _stopTimeout + KillGracePeriod, ct);
            return;
        }

        _statusSubject.OnNext(ServerStatus.Stopping);

        if (process is null) return;

        await SendCommandAsync("stop", ct);

        if (await WaitForExitAsync(exited, _stopTimeout, ct))
            return;

        Emit($"Server did not exit within {_stopTimeout.TotalSeconds:0}s — terminating the process.",
            ConsoleEntryLevel.Warn);

        KillTree(process);
        await WaitForExitAsync(exited, KillGracePeriod, ct);
    }

    public Task<string?> SendCommandAsync(string command, CancellationToken ct = default)
    {
        System.Diagnostics.Process? process;
        lock (_gate) process = _process;

        try
        {
            // HasExited is a point-in-time check — the process can still exit
            // between here and the write, so the write itself is guarded too.
            // A line break would write two lines to stdin — i.e. two console
            // commands — from a single call; ServerSupervisor already rejects
            // this, but this is the last stop before the pipe, for any caller
            // that reaches here some other way.
            if (process?.HasExited == false && !command.Contains('\n') && !command.Contains('\r'))
                process.StandardInput.WriteLine(command);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process went away mid-write; the Exited handler reports the real story.
        }

        // A managed process's reply, if any, arrives later on stdout via
        // ConsoleOutput — there is no synchronous response to return here.
        return Task.FromResult<string?>(null);
    }

    // ── Process output ────────────────────────────────────────────────────

    private void OnStandardOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;
        Publish(ConsoleOutputParser.Parse(e.Data));
    }

    private void OnStandardError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;

        var entry = ConsoleOutputParser.Parse(e.Data);

        // stderr used to be merged into stdout, so an unprefixed JVM failure such as
        // "Error: Unable to access jarfile ..." parsed as Unknown and never surfaced
        // as an error. Only unclassified lines are promoted — servers that log
        // properly levelled output to stderr keep their own levels.
        if (entry.Level is ConsoleEntryLevel.Unknown)
            entry = entry with { Level = ConsoleEntryLevel.Error };

        Publish(entry);
    }

    private void Publish(ConsoleEntry entry)
    {
        _consoleSubject.OnNext(entry);

        if (Status != ServerStatus.Starting || ServerEventParser.TryParse(entry) is not ServerReadyEvent) return;

        lock (_gate)
        {
            // Again, now that it can't change: a stop may have come in since.
            if (_status != ServerStatus.Starting) return;
            _status = ServerStatus.Running;
        }
        _statusSubject.OnNext(ServerStatus.Running);
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        var process = sender as System.Diagnostics.Process;

        int? code = null;
        try { code = process?.ExitCode; }
        catch { /* handle already released */ }

        ServerStatus next;
        lock (_gate)
        {
            // A handler left over from an earlier run must not clobber current state.
            if (!ReferenceEquals(process, _process)) return;

            _exitCode = code;
            next = _status == ServerStatus.Stopping ? ServerStatus.Stopped : ServerStatus.Crashed;
            _status = next;
        }

        // The Process object is not disposed here, inside its own event; the next
        // StartAsync (or DisposeAsync) releases it instead.

        if (next == ServerStatus.Crashed)
            Emit($"Server process exited unexpectedly (exit code {Describe(code)}).", ConsoleEntryLevel.Error);
        else if (code is not (null or 0))
            Emit($"Server process exited with code {code}.", ConsoleEntryLevel.Warn);

        _statusSubject.OnNext(next);
    }

    private static string Describe(int? code) => code?.ToString() ?? "unknown";

    // ── Helpers ───────────────────────────────────────────────────────────

    private ProcessStartInfo BuildStartInfo() => new()
    {
        FileName = Profile.JavaPath,
        Arguments = BuildArguments(),
        WorkingDirectory = Profile.WorkingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };

    private string BuildArguments()
    {
        var ramArgs = $"-Xms{Profile.MinRamMb}M -Xmx{Profile.MaxRamMb}M";
        var extra = string.IsNullOrWhiteSpace(Profile.JvmArguments) ? "" : $" {Profile.JvmArguments.Trim()}";
        return $"{ramArgs}{extra} -jar \"{Profile.JarPath}\" nogui";
    }

    /// <returns>true if the process exited within the timeout.</returns>
    private static async Task<bool> WaitForExitAsync(Task exited, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await exited.WaitAsync(timeout, ct);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    private void KillTree(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Already gone between the check and the kill.
        }
        catch (Exception ex)
        {
            Emit($"Could not terminate the server process: {ex.Message}", ConsoleEntryLevel.Error);
        }
    }

    /// <summary>Emits a panel-generated line into the console stream.</summary>
    private void Emit(string message, ConsoleEntryLevel level)
        => _consoleSubject.OnNext(new ConsoleEntry(DateTimeOffset.Now, message, message, level));

    private void PublishStatus(ServerStatus status)
    {
        lock (_gate)
        {
            if (_status == status) return;
            _status = status;
        }

        _statusSubject.OnNext(status);
    }

    // ── Disposal ──────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try
        {
            // StopAsync is bounded by _stopTimeout plus the kill grace period, so
            // host shutdown can no longer block indefinitely on a wedged JVM.
            await StopAsync();
        }
        catch { /* best-effort on shutdown */ }

        _consoleSubject.OnCompleted();
        _statusSubject.OnCompleted();
        _consoleSubject.Dispose();
        _statusSubject.Dispose();

        System.Diagnostics.Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }
        process?.Dispose();
    }
}
