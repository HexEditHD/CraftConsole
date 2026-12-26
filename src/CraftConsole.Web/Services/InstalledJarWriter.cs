using CraftConsole.Infrastructure.Http;

namespace CraftConsole.Web.Services;

/// <summary>Written is false only for a dependency that turned out to be there already.</summary>
internal readonly record struct JarWriteResult(bool Written, string? Warning);

/// <summary>
/// Shared by ModrinthService and CurseForgeService for the one write both
/// installers do: put a downloaded jar in place, and if it's replacing a
/// previously-installed file under a different name, remove the old one so
/// the server doesn't end up loading two copies of the same plugin.
/// </summary>
internal static class InstalledJarWriter
{
    /// <summary>
    /// Downloads to a temp file and moves it into place — a failed download
    /// never touches the file it would have replaced. Warning is null on a clean
    /// write, or a message for the operator when the new file is in place but
    /// the one it replaced could not be removed (most often: the server is
    /// running and still holds it open). That's a partial success, not a
    /// failure — the correct file is on disk either way.
    ///
    /// The same mod may already be there under another name, from the other site or a manual
    /// upload. A dependency is then left out; anything the user picked is written, with a warning.
    /// </summary>
    public static async Task<JarWriteResult> WriteAsync(
        DownloadService downloader, string url, string directory,
        string fileName, string? replacedFileName, bool isDependency, CancellationToken ct)
    {
        // Both current callers already sanitize via Path.GetFileName before calling
        // in, but this method has no way to know that of a future caller — refuse
        // to trust either name as anything but a bare filename.
        if (!IsPlainFileName(fileName))
            throw new InvalidOperationException($"\"{fileName}\" is not a valid plain file name.");
        if (replacedFileName is not null && !IsPlainFileName(replacedFileName))
            throw new InvalidOperationException($"\"{replacedFileName}\" is not a valid plain file name.");

        var destination = Path.Combine(directory, fileName);

        // Dot-prefixed and never .jar: WorkspaceApi's plugin scan and the
        // Minecraft server itself both glob plugins/mods for *.jar, and a
        // half-downloaded file must never be a candidate for either. Same
        // temp-then-move shape as JsonFileStore.SaveAsync, for the same reason.
        var temp = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.part");
        string? duplicate;
        try
        {
            await downloader.DownloadFileAsync(url, temp, null, ct);

            duplicate = FindSameMod(temp, directory, fileName, replacedFileName);
            if (duplicate is not null && isDependency) return new(false, null);

            try
            {
                File.Move(temp, destination, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"Could not write \"{fileName}\" — if the server is running it may be " +
                    "holding the old file open. Stop it and try again.", ex);
            }
        }
        finally
        {
            try { File.Delete(temp); } catch { /* already moved, or never created */ }
        }

        // Only ever reached once the new file is safely in place.
        var duplicateWarning = duplicate is null ? null
            : $"\"{duplicate}\" is the same mod or plugin as \"{fileName}\" — remove one of them, or the server may not start.";
        if (replacedFileName is null
            || string.Equals(replacedFileName, fileName, StringComparison.OrdinalIgnoreCase))
            return new(true, duplicateWarning);

        try
        {
            var oldPath = Path.Combine(directory, replacedFileName);
            if (File.Exists(oldPath)) File.Delete(oldPath);
            return new(true, duplicateWarning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The install still succeeded — leaking a stale jar is the lesser
            // failure next to refusing an update the operator asked for.
            return new(true, $"\"{fileName}\" was installed, but the previous file \"{replacedFileName}\" " +
                   "could not be removed — if the server is running it may be holding it open. " +
                   "Delete it manually once the server is stopped.");
        }
    }

    private static string? FindSameMod(string newJar, string directory, string fileName, string? replacedFileName)
    {
        var ids = JarIdentity.Read(newJar);
        if (ids.Count == 0) return null;
        return Directory.EnumerateFiles(directory, "*.jar")
            .Where(f => !IsNamed(f, fileName) && !IsNamed(f, replacedFileName))
            .FirstOrDefault(f => JarIdentity.Read(f).Overlaps(ids)) is { } match ? Path.GetFileName(match) : null;

        static bool IsNamed(string path, string? name)
            => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlainFileName(string fileName)
        => !string.IsNullOrEmpty(fileName)
           && fileName is not ("." or "..")
           && fileName == Path.GetFileName(fileName);
}
