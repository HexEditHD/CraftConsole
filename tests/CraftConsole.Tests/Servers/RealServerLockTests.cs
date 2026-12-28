using System.Diagnostics;
using CraftConsole.Web.Services;
using Xunit;
using Xunit.Abstractions;

namespace CraftConsole.Tests.Servers;

/// <summary>Runs only where CRAFTCONSOLE_REAL_SERVER_JAR names a Minecraft server jar (and java can run it).</summary>
public sealed class RealServerFactAttribute : FactAttribute
{
    public const string Variable = "CRAFTCONSOLE_REAL_SERVER_JAR";

    public RealServerFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 }) Skip = $"{Variable} is not set";
    }
}

/// <summary>That our lock and Minecraft's are the same lock, which a fake server can't show.</summary>
public class RealServerLockTests(ITestOutputHelper output)
{
    [RealServerFact]
    public async Task A_real_server_and_a_restore_keep_each_other_out()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cc-real-" + Guid.NewGuid());
        var world = Path.Combine(folder, "world");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "eula.txt"), "eula=true\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "server.properties"),
            "server-port=25999\nserver-ip=127.0.0.1\nview-distance=3\nlevel-type=minecraft\\:flat\n");
        try
        {
            using (var running = Start(folder))
            {
                try
                {
                    Assert.True(await OpensWorldAsync(running), "The server did not start");
                    using var locks = new WorldLocks();
                    Assert.Throws<InvalidOperationException>(() => locks.Take(world));
                    await running.StandardInput.WriteLineAsync("stop");
                    await running.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
                }
                finally { if (!running.HasExited) running.Kill(entireProcessTree: true); }
            }

            using (var locks = new WorldLocks())
            {
                locks.Take(world);
                using var keptOut = Start(folder);
                try
                {
                    Assert.False(await OpensWorldAsync(keptOut), "The server opened a locked world");
                    await keptOut.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                }
                finally { if (!keptOut.HasExited) keptOut.Kill(entireProcessTree: true); }
            }

            // So it was the lock that kept it out, and nothing is left of it afterwards.
            using var again = Start(folder);
            try { Assert.True(await OpensWorldAsync(again), "The server did not start once the lock was gone"); }
            finally { again.Kill(entireProcessTree: true); await again.WaitForExitAsync(); }
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static Process Start(string folder)
    {
        var start = new ProcessStartInfo("java")
        {
            WorkingDirectory = folder, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        foreach (var argument in (string[])["-Xmx1G", "-jar", Environment.GetEnvironmentVariable(RealServerFactAttribute.Variable)!, "nogui"])
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    /// <summary>False when it exits instead. The reason it gives differs between Linux and Windows.</summary>
    private async Task<bool> OpensWorldAsync(Process process)
    {
        while (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(3)) is { } line)
        {
            output.WriteLine(line);
            if (line.Contains("Done (")) return true;
        }
        return false;
    }
}
