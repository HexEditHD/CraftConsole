using CraftConsole.Web.Services;
using Xunit;

namespace CraftConsole.Tests.Setup;

public class PlatformPathsTests
{
    private static Func<string, string?> NoEnvironment => _ => null;
    private static Func<string, string?> Env(string value) => _ => value;

    [Fact]
    public void DefaultServerRoot_and_DefaultBackupRoot_differ_and_are_rooted()
    {
        var serverRoot = PlatformPaths.DefaultServerRoot(NoEnvironment);
        var backupRoot = PlatformPaths.DefaultBackupRoot(NoEnvironment);

        Assert.NotEqual(serverRoot, backupRoot);
        Assert.True(Path.IsPathRooted(serverRoot));
        Assert.True(Path.IsPathRooted(backupRoot));
    }

    private static Func<string, bool> Writable => _ => true;
    private static Func<string, bool> NotWritable => _ => false;

    [Fact]
    public void Linux_uses_srv_minecraft_when_the_panel_can_write_it()
    {
        if (!OperatingSystem.IsLinux()) return;

        // The .deb case: /srv/minecraft is provisioned and owned by the panel's user.
        Assert.Equal("/srv/minecraft", PlatformPaths.DefaultServerRoot(NoEnvironment, Writable));
        Assert.Equal("/srv/minecraft/backups", PlatformPaths.DefaultBackupRoot(NoEnvironment, Writable));

        // Linux ignores SystemDrive — that's a Windows-only concept.
        Assert.Equal("/srv/minecraft", PlatformPaths.DefaultServerRoot(Env("D:"), Writable));
    }

    [Fact]
    public void Linux_falls_back_to_the_home_directory_when_srv_is_not_writable()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Run from a checkout or as an ordinary user: /srv belongs to root.
        Func<string, string?> home = key => key == "HOME" ? "/home/dev" : null;

        Assert.Equal("/home/dev/minecraft-servers", PlatformPaths.DefaultServerRoot(home, NotWritable));
        Assert.Equal("/home/dev/minecraft-servers/backups", PlatformPaths.DefaultBackupRoot(home, NotWritable));
    }

    [Fact]
    public void Linux_keeps_srv_minecraft_when_there_is_no_home_to_fall_back_to()
    {
        if (!OperatingSystem.IsLinux()) return;

        Assert.Equal("/srv/minecraft", PlatformPaths.DefaultServerRoot(NoEnvironment, NotWritable));
    }

    [Fact]
    public void Linux_checks_only_the_srv_minecraft_path()
    {
        if (!OperatingSystem.IsLinux()) return;

        var probed = new List<string>();
        PlatformPaths.DefaultServerRoot(NoEnvironment, p => { probed.Add(p); return true; });

        Assert.Equal(["/srv/minecraft"], probed);
    }

    [Fact]
    public void DefaultServerRoot_uses_the_system_drive_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(@"D:\MinecraftServers", PlatformPaths.DefaultServerRoot(Env("D:")));
        Assert.Equal(@"D:\MinecraftServers\Backups", PlatformPaths.DefaultBackupRoot(Env("D:")));
    }

    [Fact]
    public void DefaultServerRoot_falls_back_to_C_drive_on_windows_when_SystemDrive_is_blank()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(@"C:\MinecraftServers", PlatformPaths.DefaultServerRoot(NoEnvironment));
        Assert.Equal(@"C:\MinecraftServers\Backups", PlatformPaths.DefaultBackupRoot(NoEnvironment));
    }
}
