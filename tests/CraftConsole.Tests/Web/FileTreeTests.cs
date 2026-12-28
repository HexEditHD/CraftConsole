using System.Text.Json;
using CraftConsole.Web.Services;
using Xunit;

namespace CraftConsole.Tests.Web;

public sealed class FileTreeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cc-tree-" + Guid.NewGuid());
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "cc-tree-out-" + Guid.NewGuid());

    public FileTreeTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _outside })
            try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private void File_(string path)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "x");
    }

    // Windows lets only administrators and developer mode create links.
    private static bool TryLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (IOException) when (OperatingSystem.IsWindows()) { return false; }
    }

    private static IEnumerable<string> Paths(List<FileNode> nodes)
        => nodes.SelectMany(n => n.IsDirectory ? Paths(n.Children) : [n.Path]);

    private (List<FileNode> Nodes, bool Truncated) Build(int max = FileTree.MaxEntries)
        => FileTree.Build(_root, n => n.EndsWith(".yml"), max);

    [Fact]
    public void Folders_come_first_and_empty_ones_are_left_out()
    {
        File_("b.jar"); File_("a.yml"); File_("world/region/r.0.0.mca");
        Directory.CreateDirectory(Path.Combine(_root, "empty", "deeper"));

        var (nodes, truncated) = Build();

        Assert.False(truncated);
        Assert.Equal(["world", "a.yml", "b.jar"], nodes.Select(n => n.Name));
        Assert.Equal([false, true, false], nodes.Select(n => n.IsEditable));
        Assert.Equal(["world/region/r.0.0.mca", "a.yml", "b.jar"], Paths(nodes));
        Assert.Equal(1, nodes[1].Size);
    }

    [Fact]
    public void Links_that_loop_do_not_make_it_endless()
    {
        File_("plugins/a/config.yml");
        if (!TryLink(Path.Combine(_root, "plugins", "a", "up0"), "..")) return;
        TryLink(Path.Combine(_root, "plugins", "a", "up1"), "..");
        TryLink(Path.Combine(_root, "plugins", "top"), _root);
        TryLink(Path.Combine(_root, "self"), "self");

        var build = Task.Run(() => Build());

        Assert.True(build.Wait(TimeSpan.FromSeconds(20)));
        // A link to itself leads nowhere, so it may show as a file.
        Assert.Equal(["plugins/a/config.yml"], Paths(build.Result.Nodes).Where(p => p != "self"));
        Assert.False(build.Result.Truncated);
    }

    [Fact]
    public void A_linked_folder_is_listed_once_and_real_folders_win()
    {
        File.WriteAllText(Path.Combine(_outside, "level.dat"), "x");
        File_("z/inside.yml");
        if (!TryLink(Path.Combine(_root, "a-link"), Path.Combine(_root, "z"))) return;
        TryLink(Path.Combine(_root, "world"), _outside);

        Assert.Equal(["world/level.dat", "z/inside.yml"], Paths(Build().Nodes));
    }

    [Fact]
    public void Too_many_files_or_levels_are_cut_off_and_reported()
    {
        for (var i = 0; i < 20; i++) File_($"f{i}.yml");
        var (few, truncated) = Build(max: 5);
        Assert.True(truncated);
        Assert.Equal(5, Paths(few).Count());

        File_(string.Concat(Enumerable.Repeat("d/", 60)) + "deep.yml");
        // On both sides of it, whichever is read first: only the deep folder is cut short.
        File_(string.Concat(Enumerable.Repeat("c/", FileTree.MaxDepth - 1)) + "ok1.yml");
        File_(string.Concat(Enumerable.Repeat("e/", FileTree.MaxDepth - 1)) + "ok2.yml");
        var (deep, cut) = Build();
        Assert.True(cut);
        Assert.Contains(Paths(deep), p => p.EndsWith("ok1.yml"));
        Assert.Contains(Paths(deep), p => p.EndsWith("ok2.yml"));
        Assert.DoesNotContain(Paths(deep), p => p.EndsWith("deep.yml"));
        JsonSerializer.Serialize(new { Nodes = deep }, Json.Options); // has its own depth limit
    }
}
