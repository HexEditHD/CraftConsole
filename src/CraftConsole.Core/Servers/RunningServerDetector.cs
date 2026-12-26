using System.Globalization;
using System.Text.RegularExpressions;
using CraftConsole.Core.Models;

namespace CraftConsole.Core.Servers;

/// <summary>A Minecraft server found running on this machine, whoever started it.</summary>
/// <param name="ExtraArguments">
/// Options after the JAR other than nogui. A profile has nowhere to keep them, so
/// they are lost the next time the panel launches this server.
/// </param>
/// <param name="Problem">Why no profile can be made from it; null when one can.</param>
public sealed record RunningServer(
    JavaProcess Process,
    string Name,
    string? WorkingDirectory,
    string JarPath,
    int MinRamMb,
    int MaxRamMb,
    string JvmArguments,
    IReadOnlyList<string> ExtraArguments,
    ServerType Type,
    string MinecraftVersion,
    int Port,
    string? Problem)
{
    public ServerProfile ToProfile() => new()
    {
        Name = Name,
        JarPath = JarPath,
        WorkingDirectory = WorkingDirectory ?? "",
        JavaPath = Process.JavaPath,
        MinRamMb = MinRamMb,
        MaxRamMb = MaxRamMb,
        JvmArguments = JvmArguments,
        Type = Type,
        MinecraftVersion = MinecraftVersion,
    };
}

/// <summary>Picks the Minecraft servers out of the running java processes. Read-only.</summary>
public sealed partial class RunningServerDetector(Func<IEnumerable<JavaProcess>>? processes = null)
{
    private const int DefaultMinRamMb = 512, DefaultMaxRamMb = 2048, DefaultPort = 25565;

    private readonly Func<IEnumerable<JavaProcess>> _processes = processes ?? JavaProcessInspector.FindAll;

    public List<RunningServer> FindAll()
        => [.. _processes().Select(Describe).OfType<RunningServer>()];

    public RunningServer? FindIn(string directory)
        => FindAll().FirstOrDefault(s => s.WorkingDirectory is { } dir && SameDirectory(dir, directory));

    public static bool SameDirectory(string a, string b)
        => string.Equals(RealPath(a), RealPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Whether the two are the same folder or one is inside the other.</summary>
    public static bool Overlap(string a, string b)
    {
        static string WithSeparator(string path)
            => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

        var (first, second) = (WithSeparator(RealPath(a)), WithSeparator(RealPath(b)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return first.StartsWith(second, comparison) || second.StartsWith(first, comparison);
    }

    /// <summary>Null when the process isn't a Minecraft server.</summary>
    internal static RunningServer? Describe(JavaProcess process)
    {
        var args = process.Arguments;
        var jarFlag = args.ToList().IndexOf("-jar");
        var jar = jarFlag >= 0 && jarFlag + 1 < args.Count ? args[jarFlag + 1] : null;
        var jarName = Path.GetFileName(jar) ?? "";
        var dir = process.WorkingDirectory;

        // Forge and NeoForge installers run in the server's own folder too.
        if (jarName.Contains("installer", StringComparison.OrdinalIgnoreCase)) return null;

        var isServer = dir is not null
            ? File.Exists(Path.Combine(dir, "server.properties")) || File.Exists(Path.Combine(dir, "eula.txt"))
            : args.Any(IsNoGui) || ServerJarName().IsMatch(jarName);
        if (!isServer) return null;

        int min = DefaultMinRamMb, max = DefaultMaxRamMb;
        var jvm = new List<string>();
        foreach (var arg in args.Take(jar is null ? 0 : jarFlag))
        {
            if (arg.StartsWith("-Xms", StringComparison.Ordinal) && ParseMegabytes(arg[4..]) is { } ms) min = ms;
            else if (arg.StartsWith("-Xmx", StringComparison.Ordinal) && ParseMegabytes(arg[4..]) is { } mx) max = mx;
            else jvm.Add(arg.Any(char.IsWhiteSpace) ? $"\"{arg}\"" : arg);
        }

        var problem = dir is null
            ? "It runs under a different user account, so the panel can't read its folder. Run the panel as that user, or connect over RCON."
            : jar is null
                ? "It wasn't started with -jar, so the panel wouldn't know how to start it again. Connect over RCON instead."
                : null;

        return new RunningServer(
            process,
            Name: dir is not null && Path.GetFileName(dir) is { Length: > 0 } folder ? folder : "Minecraft server",
            dir,
            JarPath: jar is null ? "" : dir is null ? jar : Path.GetFullPath(jar, dir),
            Math.Min(min, max), max,
            string.Join(' ', jvm),
            [.. args.Skip(jarFlag + 2).Where(a => jar is not null && !IsNoGui(a))],
            DetectType(jarName, dir),
            DetectVersion(jarName),
            dir is not null && int.TryParse(ServerProperties.Read(dir, "server-port"), out var port) ? port : DefaultPort,
            problem);
    }

    private static bool IsNoGui(string arg) => arg is "nogui" or "--nogui";

    /// <summary>-Xmx values: a bare number is bytes, otherwise k/m/g/t.</summary>
    internal static int? ParseMegabytes(string value)
    {
        if (value.Length == 0) return null;
        var unit = char.ToLowerInvariant(value[^1]);
        var digits = char.IsDigit(unit) ? value : value[..^1];
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;

        double? mb = unit switch
        {
            'k' => n / 1024.0,
            'm' => n,
            'g' => n * 1024.0,
            't' => n * 1024.0 * 1024.0,
            _ when char.IsDigit(unit) => n / 1024.0 / 1024.0,
            _ => null,
        };
        return mb is >= 1 and <= int.MaxValue ? (int)mb : null;
    }

    private static ServerType DetectType(string jarName, string? dir)
    {
        var name = jarName.ToLowerInvariant();
        if (name.Contains("purpur")) return ServerType.Purpur;
        if (name.Contains("paper")) return ServerType.Paper;
        if (name.Contains("spigot")) return ServerType.Spigot;
        if (name.Contains("neoforge")) return ServerType.NeoForge;
        if (name.Contains("forge")) return ServerType.Forge;
        if (name.Contains("fabric")) return ServerType.Fabric;
        if (dir is null) return ServerType.Vanilla;

        // Plenty of servers run from a plain "server.jar"; go by what each one leaves
        // behind. Forks first: Purpur also writes Paper's files, and Paper Spigot's.
        bool Has(params string[] parts) => Path.Exists(Path.Combine([dir, .. parts]));
        if (Has("purpur.yml")) return ServerType.Purpur;
        if (Has("config", "paper-global.yml") || Has("paper.yml")) return ServerType.Paper;
        if (Has("spigot.yml")) return ServerType.Spigot;
        if (Has("libraries", "net", "neoforged")) return ServerType.NeoForge;
        if (Has("libraries", "net", "minecraftforge")) return ServerType.Forge;
        if (Has(".fabric") || Has("fabric-server-launcher.properties")) return ServerType.Fabric;
        return ServerType.Vanilla;
    }

    private static string DetectVersion(string jarName)
        // NeoForge's JARs carry the loader's version, not Minecraft's.
        => jarName.Contains("neoforge", StringComparison.OrdinalIgnoreCase) ? "" : VersionNumber().Match(jarName).Value;

    /// <summary>Resolves links in every component: the kernel reports real paths, profiles hold whatever was typed.</summary>
    private static string RealPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            if (Path.GetDirectoryName(full) is not { } parent) return full;
            var here = Path.Combine(RealPath(parent), Path.GetFileName(full));
            return Directory.ResolveLinkTarget(here, returnFinalTarget: true) is { } target
                ? RealPath(target.FullName)
                : here;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return full; }
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionNumber();

    [GeneratedRegex("paper|purpur|spigot|forge|fabric-server|minecraft_server", RegexOptions.IgnoreCase)]
    private static partial Regex ServerJarName();
}
