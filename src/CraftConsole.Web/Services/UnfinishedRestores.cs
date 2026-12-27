using System.Text.Json;
using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

/// <summary>The folder holds part of a restore, so what's in it is a mix of two worlds.</summary>
public sealed class UnfinishedRestoreException(string message) : InvalidOperationException(message);

/// <summary>
/// Remembers restores that began writing and never finished, across the panel being killed or
/// the power going. Nothing else gives them away: the server starts on such a world without
/// a single error. Noted before the first file is written, cleared after the last.
/// </summary>
public sealed class UnfinishedRestores
{
    public sealed record Entry(string JobName, string Archive, List<string> Folders, DateTimeOffset StartedAt);

    private readonly object _lock = new();
    private readonly string _path;
    private readonly List<Entry> _entries;

    public UnfinishedRestores(string appDataPath)
    {
        _path = Path.Combine(appDataPath, "unfinished-restores.json");
        try { _entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_path)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _entries = []; }
    }

    public void Begin(string jobName, string archive, IReadOnlyList<string> folders)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => Covers(folders, e));
            _entries.Add(new Entry(jobName, archive, [.. folders], DateTimeOffset.Now));
            Save();
        }
    }

    /// <summary>A restore into these folders finished, which also makes good any earlier one there.</summary>
    public void Complete(IReadOnlyList<string> folders)
    {
        lock (_lock)
            if (_entries.RemoveAll(e => Covers(folders, e)) > 0) Save();
    }

    /// <summary>The user chose to carry on with the world as it is.</summary>
    public void Accept(string folder)
    {
        lock (_lock)
            if (_entries.RemoveAll(e => Touches(e, folder)) > 0) Save();
    }

    public Entry? Find(string folder)
    {
        lock (_lock) return _entries.FirstOrDefault(e => Touches(e, folder));
    }

    public void ThrowIfUnfinished(string folder)
    {
        if (Find(folder) is { } entry)
            throw new UnfinishedRestoreException(
                $"Restoring \"{entry.JobName}\" into this folder on {entry.StartedAt:yyyy-MM-dd HH:mm} didn't finish, " +
                "so the world may be part old and part new. Restore the backup again first.");
    }

    private static bool Touches(Entry entry, string folder)
        => entry.Folders.Any(f => RunningServerDetector.Overlap(f, folder));

    private static bool Covers(IReadOnlyList<string> folders, Entry entry)
        => entry.Folders.All(old => folders.Any(f => RunningServerDetector.SameDirectory(f, old)));

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        using (var file = File.Create(temp))
        {
            JsonSerializer.Serialize(file, _entries);
            file.Flush(flushToDisk: true); // has to outlive a power cut
        }
        File.Move(temp, _path, overwrite: true);
    }
}
