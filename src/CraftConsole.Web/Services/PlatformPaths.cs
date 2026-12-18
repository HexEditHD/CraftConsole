namespace CraftConsole.Web.Services;

/// <summary>
/// Sensible per-OS defaults for where a user would put server and backup data —
/// distinct from <see cref="DataPath"/>, which resolves where the panel keeps
/// its own settings/profiles/logs. Never used to create directories at startup;
/// only as prefilled suggestions the user can overwrite.
/// </summary>
public static class PlatformPaths
{
    private const string LinuxServerRoot = "/srv/minecraft";

    /// <param name="environment">
    /// Environment-variable lookup; defaults to the real environment. Injectable for tests.
    /// </param>
    /// <param name="canWrite">
    /// Whether the panel could create or write a path; defaults to a real probe
    /// (<see cref="PathPermissions.CanCreateOrWrite"/>). Injectable for tests.
    /// </param>
    public static string DefaultServerRoot(
        Func<string, string?>? environment = null, Func<string, bool>? canWrite = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        canWrite ??= PathPermissions.CanCreateOrWrite;

        if (OperatingSystem.IsWindows())
            return Path.Combine(SystemDrive(environment), "MinecraftServers");

        // /srv is the FHS location for data served by this host, and the .deb
        // provisions /srv/minecraft owned by the panel's own user. Run any other
        // way — from a source checkout, or as an ordinary user — /srv is root's,
        // and suggesting it only leads to "access denied" on the first download;
        // the home directory is the one such a user can always write.
        if (OperatingSystem.IsLinux() && canWrite(LinuxServerRoot))
            return LinuxServerRoot;

        if (environment("HOME") is { Length: > 0 } home)
            return Path.Combine(home, "minecraft-servers");

        return LinuxServerRoot;
    }

    /// <summary>
    /// A "backups" folder inside the server root, on every OS. On Linux this was a
    /// sibling, /srv/minecraft-backups, which the .deb never created — so the
    /// suggested backup folder wasn't writable even on a packaged install.
    /// </summary>
    public static string DefaultBackupRoot(
        Func<string, string?>? environment = null, Func<string, bool>? canWrite = null)
        => Path.Combine(
            DefaultServerRoot(environment, canWrite),
            OperatingSystem.IsWindows() ? "Backups" : "backups");

    private static string SystemDrive(Func<string, string?> environment)
        => environment("SystemDrive") is { Length: > 0 } drive ? drive : "C:";
}
