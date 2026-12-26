using System.IO.Compression;
using CraftConsole.Infrastructure.Http;
using CraftConsole.Web.Services;
using Xunit;

namespace CraftConsole.Tests.Web;

public class InstalledJarWriterTests : IDisposable
{
    private static readonly DownloadService Downloader = new(new HttpClient());
    private readonly string _tempDir;

    public InstalledJarWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cc-jar-writer-test-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Theory]
    [InlineData("../evil.jar")]
    [InlineData("sub/evil.jar")]
    [InlineData("plugins/../../evil.jar")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    public async Task WriteAsync_rejects_a_file_name_that_is_not_a_plain_file_name(string fileName)
    {
        // The guard must fire before any network access — no fake/working downloader
        // handler is wired up, so a false negative here would surface as a real
        // outbound request failure instead of silently passing.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InstalledJarWriter.WriteAsync(
                Downloader, "http://example.invalid/x.jar", _tempDir, fileName, null, false, CancellationToken.None));
    }

    [Theory]
    [InlineData("../old.jar")]
    [InlineData("sub/old.jar")]
    public async Task WriteAsync_rejects_an_unsafe_replaced_file_name_even_when_the_new_name_is_safe(string replacedFileName)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InstalledJarWriter.WriteAsync(
                Downloader, "http://example.invalid/x.jar", _tempDir, "new.jar", replacedFileName, false, CancellationToken.None));
    }

    // ── The same mod under another file name ─────────────────────────────

    private sealed class Serves(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(body) });
    }

    private static byte[] Jar(string entry, string text)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry(entry).Open()))
            writer.Write(text);
        return buffer.ToArray();
    }

    private Task<JarWriteResult> WriteAsync(byte[] jar, string? replaced, bool isDependency)
        => InstalledJarWriter.WriteAsync(new DownloadService(new HttpClient(new Serves(jar))),
            "http://example.invalid/x.jar", _tempDir, "new.jar", replaced, isDependency, CancellationToken.None);

    [Theory]
    [InlineData("fabric.mod.json", """{"id":"balm"}""")]
    [InlineData("META-INF/neoforge.mods.toml", "[[mods]]\nmodId = \"balm\"\n[[dependencies.balm]]\nmodId=\"minecraft\"")]
    [InlineData("plugin.yml", "name: 'Balm'\nversion: 1")]
    public async Task A_dependency_already_there_under_another_name_is_left_out(string entry, string text)
    {
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "manual.jar"), Jar(entry, text));

        var dependency = await WriteAsync(Jar(entry, text), null, isDependency: true);

        Assert.False(dependency.Written);
        Assert.Equal("manual.jar", Path.GetFileName(Assert.Single(Directory.GetFiles(_tempDir))));

        var picked = await WriteAsync(Jar(entry, text), null, isDependency: false);
        Assert.True(picked.Written);
        Assert.Contains("manual.jar", picked.Warning);
    }

    [Fact]
    public async Task A_different_mod_or_the_file_being_replaced_is_not_a_duplicate()
    {
        const string toml = "[[mods]]\nmodId=\"{0}\"\n[[dependencies.x]]\nmodId=\"neoforge\"";
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "other.jar"), Jar("META-INF/neoforge.mods.toml", string.Format(toml, "other")));
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "old.jar"), Jar("META-INF/neoforge.mods.toml", string.Format(toml, "balm")));

        var result = await WriteAsync(Jar("META-INF/neoforge.mods.toml", string.Format(toml, "balm")), "old.jar", isDependency: false);

        Assert.Equal(new JarWriteResult(true, null), result);
        Assert.False(File.Exists(Path.Combine(_tempDir, "old.jar")));
    }

    // ── Which file the panel picks by itself ─────────────────────────────

    [Theory]
    [InlineData("beta,release", null, 1)]
    [InlineData("beta,alpha", null, 0)]     // nothing stable to prefer
    [InlineData("beta,release", 1, 1)]
    [InlineData("beta,release,alpha", 2, 0)] // already on a pre-release: keep going forward
    public void Pick_prefers_a_release_unless_a_prerelease_is_installed(string channels, int? installed, int expected)
    {
        var files = channels.Split(',').Select((c, i) => Tuple.Create(i, c)).ToList();
        Assert.Equal(expected, NewestFile.Pick(files, f => f.Item2, f => f.Item1 == installed).Item1);
    }
}
