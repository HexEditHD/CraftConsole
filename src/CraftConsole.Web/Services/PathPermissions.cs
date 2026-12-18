namespace CraftConsole.Web.Services;

/// <summary>
/// Whether the panel's own OS account can write somewhere, and a plain-language
/// explanation when it can't. The raw exception text ("Access to the path
/// '/srv/x' is denied.") says nothing about why or what to do — the usual cause
/// is simply that the panel runs as an account that doesn't own the folder.
/// </summary>
public static class PathPermissions
{
    /// <summary>
    /// True if <paramref name="path"/> exists and is writable, or doesn't exist yet
    /// but could be created — i.e. its nearest existing ancestor is writable.
    /// Probes with a temporary file that is deleted on close; nothing is left behind.
    /// </summary>
    public static bool CanCreateOrWrite(string path)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(path));
            while (dir is not null && !dir.Exists)
                dir = dir.Parent;
            if (dir is null) return false;

            var probe = Path.Combine(dir.FullName, $".craftconsole-write-test-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True for the exceptions .NET raises when the OS refuses on permissions.</summary>
    public static bool IsPermissionDenied(Exception ex)
        => ex is UnauthorizedAccessException
           || ex.InnerException is UnauthorizedAccessException;

    /// <summary>
    /// Explains a permission failure on <paramref name="path"/>: which account the
    /// panel runs as, and a folder that account can use instead. On Linux it also
    /// gives the one-liner to grant access, since the .deb runs as a dedicated
    /// "craftconsole" user that owns nothing outside its own folders.
    /// </summary>
    public static string Explain(string path, string suggestion, string? user = null, bool? linux = null)
    {
        user ??= Environment.UserName;
        var message =
            $"CraftConsole can't write to \"{path}\" — it runs as the user \"{user}\", which doesn't have " +
            $"permission there. Choose a folder that user owns, such as \"{suggestion}\"";

        return (linux ?? OperatingSystem.IsLinux())
            ? $"{message}, or grant access with: sudo mkdir -p \"{path}\" && sudo chown {user} \"{path}\""
            : $"{message}.";
    }
}
