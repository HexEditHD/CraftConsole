using CraftConsole.Web.Services;
using Xunit;

namespace CraftConsole.Tests.Setup;

public class PathPermissionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cc-perm-test-" + Guid.NewGuid());

    public PathPermissionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Restore write access first, or the read-only test's folder can't be deleted.
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void A_writable_folder_is_writable_and_the_probe_leaves_nothing_behind()
    {
        Assert.True(PathPermissions.CanCreateOrWrite(_dir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
    }

    [Fact]
    public void A_missing_folder_under_a_writable_one_can_be_created()
    {
        Assert.True(PathPermissions.CanCreateOrWrite(Path.Combine(_dir, "does", "not", "exist")));
        Assert.False(Directory.Exists(Path.Combine(_dir, "does")));   // checking created nothing
    }

    [Fact]
    public void A_folder_the_user_cannot_write_is_reported_as_not_writable()
    {
        // root bypasses permission bits, so this only means something as an ordinary user.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;

        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.False(PathPermissions.CanCreateOrWrite(_dir));
        Assert.False(PathPermissions.CanCreateOrWrite(Path.Combine(_dir, "child")));
    }

    [Fact]
    public void The_explanation_names_the_folder_the_account_and_an_alternative()
    {
        var linux = PathPermissions.Explain("/srv/Minecraft", "/home/dev/minecraft-servers/my-server", user: "dev", linux: true);

        Assert.Contains("\"/srv/Minecraft\"", linux);
        Assert.Contains("\"dev\"", linux);
        Assert.Contains("/home/dev/minecraft-servers/my-server", linux);
        Assert.Contains("sudo chown dev \"/srv/Minecraft\"", linux);

        var windows = PathPermissions.Explain(@"D:\Locked", @"C:\MinecraftServers\my-server", user: "Alex", linux: false);
        Assert.DoesNotContain("sudo", windows);
        Assert.EndsWith(".", windows);
    }

    [Fact]
    public void Permission_denied_is_recognised_directly_or_wrapped()
    {
        Assert.True(PathPermissions.IsPermissionDenied(new UnauthorizedAccessException()));
        Assert.True(PathPermissions.IsPermissionDenied(new IOException("x", new UnauthorizedAccessException())));
        Assert.False(PathPermissions.IsPermissionDenied(new IOException("disk full")));
    }
}
