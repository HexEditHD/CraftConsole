using System.Text.Json;

namespace CraftConsole.Web.Services;

/// <summary>
/// Folders a restore unpacks into. They can be as big as the world, so they are written down
/// before use: if the panel is killed, the next one deletes them.
/// </summary>
internal sealed class RestoreLeftovers
{
    public const string Prefix = ".craftconsole-restore-";

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger _log;
    private readonly List<string> _folders;

    public RestoreLeftovers(string appDataPath, ILogger log)
    {
        _path = Path.Combine(appDataPath, "restore-folders.json");
        _log = log;
        try { _folders = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_path)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _folders = []; }
    }

    /// <summary>Deletes what an earlier panel left behind.</summary>
    public void DeleteOld()
    {
        List<string> old;
        lock (_lock) old = [.. _folders];
        if (old.Count > 0) Delete(old);
    }

    public void Add(IEnumerable<string> folders)
    {
        lock (_lock)
        {
            _folders.AddRange(folders);
            Save();
        }
    }

    public void Delete(IReadOnlyCollection<string> folders)
    {
        foreach (var folder in folders)
        {
            // The list comes from a file, so never delete anything that isn't plainly one of these.
            if (!Path.GetFileName(folder).StartsWith(Prefix, StringComparison.Ordinal)) continue;
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not delete {Folder}; it will be tried again at the next start", folder);
            }
        }

        lock (_lock)
            if (_folders.RemoveAll(f => folders.Contains(f) && !Directory.Exists(f)) > 0) Save();
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_folders));
        File.Move(temp, _path, overwrite: true);
    }
}
