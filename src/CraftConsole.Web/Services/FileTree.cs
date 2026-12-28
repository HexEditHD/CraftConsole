using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

public sealed record FileNode(string Name, string Path, bool IsDirectory, bool IsEditable, long Size, List<FileNode> Children);

/// <summary>Lists a server's folder for the file editor.</summary>
internal static class FileTree
{
    internal const int MaxEntries = 100_000;
    internal const int MaxDepth = 28; // each level is two in the JSON, whose limit is 64

    /// <summary>
    /// Every real folder is listed once, however many links lead to it, so links that loop can't
    /// make this endless. Links come last: a folder that is also there itself is shown there.
    /// </summary>
    public static (List<FileNode> Nodes, bool Truncated) Build(string root, Func<string, bool> isEditable, int maxEntries = MaxEntries)
    {
        List<FileNode> top = [];
        HashSet<string> seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var realRoot = RunningServerDetector.RealPath(root);
        seen.Add(realRoot);
        Queue<(string Folder, string Real, List<FileNode> Into, int Depth)> folders = new([(root, realRoot, top, 1)]);
        Queue<(string Link, List<FileNode> Into, int Depth)> links = new();
        var entries = 0;
        var truncated = false;

        while (entries <= maxEntries)
        {
            if (!folders.TryDequeue(out var current))
            {
                if (!links.TryDequeue(out var link)) break;
                var target = RunningServerDetector.RealPath(link.Link);
                if (!seen.Add(target)) continue;
                current = (link.Link, target, link.Into, link.Depth);
            }

            try
            {
                foreach (var entry in new DirectoryInfo(current.Folder).EnumerateFileSystemInfos())
                {
                    if (++entries > maxEntries) { truncated = true; break; }

                    var path = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                    if (Directory.Exists(entry.FullName))
                    {
                        if (current.Depth >= MaxDepth) { truncated = true; continue; }
                        var node = new FileNode(entry.Name, path, true, false, 0, []);
                        current.Into.Add(node);
                        if (entry.LinkTarget is not null)
                            links.Enqueue((entry.FullName, node.Children, current.Depth + 1));
                        else if (Path.Combine(current.Real, entry.Name) is var real && seen.Add(real))
                            folders.Enqueue((entry.FullName, real, node.Children, current.Depth + 1));
                    }
                    else if (File.Exists(entry.FullName))
                        current.Into.Add(new FileNode(entry.Name, path, false, isEditable(entry.Name), Size(entry.FullName), []));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not ours to read */ }
        }

        Tidy(top);
        return (top, truncated);
    }

    /// <summary>Drops empty folders and sorts the rest, folders first.</summary>
    private static void Tidy(List<FileNode> nodes)
    {
        foreach (var node in nodes) Tidy(node.Children);
        nodes.RemoveAll(n => n.IsDirectory && n.Children.Count == 0);
        nodes.Sort((a, b) => a.IsDirectory != b.IsDirectory
            ? b.IsDirectory.CompareTo(a.IsDirectory)
            : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
    }

    private static long Size(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; } // gone since
    }
}
