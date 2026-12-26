using System.Net;
using CraftConsole.Infrastructure.Http;
using Xunit;

namespace CraftConsole.Tests.Setup;

public class DownloadServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cc-download-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Gives a few bytes, then whatever <paramref name="then"/> does.</summary>
    private sealed class Body(Func<int> then) : MemoryStream
    {
        private bool _started;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_started) return ValueTask.FromResult(then());
            _started = true;
            "new"u8.CopyTo(buffer.Span);
            return ValueTask.FromResult(3);
        }
    }

    private sealed class Handler(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
    }

    [Fact]
    public async Task The_file_only_takes_its_real_name_once_complete()
    {
        var path = Path.Combine(_dir, "server.jar");
        File.WriteAllText(path, "old");
        string? during = null;
        var service = new DownloadService(new HttpClient(new Handler(new Body(() =>
        {
            during = File.ReadAllText(path);
            return 0;
        }))));

        await service.DownloadFileAsync("https://x.test/server.jar", path);

        Assert.Equal("old", during);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_download_that_breaks_off_leaves_the_old_file_and_nothing_else()
    {
        var path = Path.Combine(_dir, "server.jar");
        File.WriteAllText(path, "old");
        var service = new DownloadService(new HttpClient(new Handler(new Body(() => throw new IOException("lost")))));

        await Assert.ThrowsAsync<IOException>(() => service.DownloadFileAsync("https://x.test/server.jar", path));

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }
}
