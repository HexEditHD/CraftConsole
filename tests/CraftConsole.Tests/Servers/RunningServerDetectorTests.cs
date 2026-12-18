using CraftConsole.Core.Models;
using CraftConsole.Core.Process;
using CraftConsole.Core.Servers;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>Turning a java command line into a profile, without any process involved.</summary>
public sealed class RunningServerDetectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cc-detect-" + Guid.NewGuid());

    public RunningServerDetectorTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "server.properties"), "server-port=25570\n");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static JavaProcess Java(string? dir, params string[] args)
        => new(4242, 1, DateTimeOffset.Now, "/usr/bin/java", args, dir);

    [Fact]
    public void A_server_started_with_jar_becomes_a_complete_profile()
    {
        var server = RunningServerDetector.Describe(Java(_dir,
            "-Xms1G", "-Xmx4096M", "-XX:+UseG1GC", "-Dname=two words",
            "-jar", "paper-1.21.4-120.jar", "--port", "25580", "nogui"))!;

        Assert.Null(server.Problem);
        Assert.Equal(25570, server.Port);
        Assert.Equal(["--port", "25580"], server.ExtraArguments);

        var profile = server.ToProfile();
        Assert.Equal(Path.GetFileName(_dir), profile.Name);
        Assert.Equal(ConnectionMode.Managed, profile.Mode);
        Assert.Equal(Path.Combine(_dir, "paper-1.21.4-120.jar"), profile.JarPath);
        Assert.Equal(_dir, profile.WorkingDirectory);
        Assert.Equal("/usr/bin/java", profile.JavaPath);
        Assert.Equal((1024, 4096), (profile.MinRamMb, profile.MaxRamMb));
        Assert.Equal("-XX:+UseG1GC \"-Dname=two words\"", profile.JvmArguments);
        Assert.Equal((ServerType.Paper, "1.21.4"), (profile.Type, profile.MinecraftVersion));
    }

    [Theory]
    [InlineData("512m", 512)]
    [InlineData("2G", 2048)]
    [InlineData("1048576k", 1024)]
    [InlineData("1073741824", 1024)]
    [InlineData("", null)]
    [InlineData("lots", null)]
    public void Memory_sizes_are_read_in_every_unit_java_accepts(string value, int? expected)
        => Assert.Equal(expected, RunningServerDetector.ParseMegabytes(value));

    [Theory]
    [InlineData("config/paper-global.yml", ServerType.Paper)]
    [InlineData("spigot.yml", ServerType.Spigot)]
    [InlineData("libraries/net/neoforged/x", ServerType.NeoForge)]
    [InlineData("fabric-server-launcher.properties", ServerType.Fabric)]
    [InlineData("ops.json", ServerType.Vanilla)]
    public void A_plain_server_jar_is_identified_by_its_folder(string file, ServerType expected)
    {
        var path = Path.Combine(_dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");

        Assert.Equal(expected, RunningServerDetector.Describe(Java(_dir, "-jar", "server.jar"))!.Type);
    }

    [Fact]
    public void Java_programs_that_are_not_servers_are_ignored()
    {
        Assert.Null(RunningServerDetector.Describe(Java(Path.GetTempPath(), "-jar", "gradle.jar")));
        Assert.Null(RunningServerDetector.Describe(Java(null, "-jar", "gradle.jar")));
        Assert.Null(RunningServerDetector.Describe(Java(_dir, "-jar", "forge-1.20.1-installer.jar")));
    }

    [Fact]
    public void Servers_that_cannot_become_a_profile_say_why()
    {
        var otherUser = RunningServerDetector.Describe(Java(null, "-jar", "paper.jar", "nogui"))!;
        Assert.Contains("different user", otherUser.Problem);

        var forge = RunningServerDetector.Describe(Java(_dir, "@user_jvm_args.txt", "@unix_args.txt", "nogui"))!;
        Assert.Contains("-jar", forge.Problem);
    }

    [Fact]
    public void A_folder_reached_through_a_link_is_the_same_folder()
    {
        if (OperatingSystem.IsWindows()) return; // links need elevation there
        var link = _dir + "-link";
        Directory.CreateSymbolicLink(link, _dir);
        try
        {
            Directory.CreateDirectory(Path.Combine(_dir, "sub"));
            Assert.True(RunningServerDetector.SameDirectory(Path.Combine(link, "sub"), Path.Combine(_dir, "sub") + "/"));
            Assert.False(RunningServerDetector.SameDirectory(link, Path.Combine(_dir, "sub")));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Join_and_leave_are_recognised_with_the_prefix_newer_versions_add()
    {
        static ServerEvent? Parse(string line) => ServerEventParser.TryParse(ConsoleOutputParser.Parse(line));

        Assert.IsType<PlayerJoinedEvent>(Parse("[22:48:27] [Server thread/INFO]: System chat: Steve joined the game"));
        Assert.Equal(new PlayerLeftEvent("Steve"), Parse("[22:49:56] [Server thread/INFO]: System chat: Steve left the game"));
        Assert.IsType<PlayerChatEvent>(Parse("[22:49:56] [Server thread/INFO]: <Eve> System chat: Steve left the game"));
    }
}
