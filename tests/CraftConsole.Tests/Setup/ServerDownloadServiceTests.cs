using System.Net;
using System.Text;
using CraftConsole.Core.Models;
using CraftConsole.Infrastructure.Http;
using Xunit;

namespace CraftConsole.Tests.Setup;

public class ServerDownloadServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<string> _bodies;
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHandler(params string[] bodies) => _bodies = new Queue<string>(bodies);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_bodies.Dequeue(), Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }
    }

    private static ServerDownloadService NewService(params string[] bodies)
    {
        var handler = new StubHandler(bodies);
        return new ServerDownloadService(new HttpClient(handler), new DownloadService(new HttpClient(handler)));
    }

    // ── Paper (v3) ───────────────────────────────────────────────────────

    [Fact]
    public async Task Paper_versions_flatten_the_v3_object_shape_newest_first()
    {
        const string body = """
            {
              "versions": {
                "26.2": ["26.2", "26.2-rc-2"],
                "1.21": ["1.21.11", "1.21"]
              }
            }
            """;
        var service = NewService(body);

        var versions = await service.FetchVersionsAsync(ServerType.Paper);

        Assert.Equal(["26.2", "26.2-rc-2", "1.21.11", "1.21"], versions);
    }

    [Fact]
    public async Task Paper_requests_send_a_descriptive_user_agent()
    {
        var handler = new StubHandler("""{"versions":{"26.2":["26.2"]}}""");
        var service = new ServerDownloadService(new HttpClient(handler), new DownloadService(new HttpClient(handler)));

        await service.FetchVersionsAsync(ServerType.Paper);

        Assert.NotEmpty(handler.Requests);
        Assert.NotEmpty(handler.Requests[0].Headers.UserAgent);
    }

    [Fact]
    public async Task Paper_resolve_reads_the_content_addressed_download_url_verbatim()
    {
        const string buildBody = """
            {
              "downloads": {
                "server:default": {
                  "name": "paper-1.21.9-59.jar",
                  "url": "https://fill-data.papermc.io/v1/objects/abc123/paper-1.21.9-59.jar"
                }
              }
            }
            """;
        var service = NewService(buildBody);

        var (version, url) = await service.ResolveVersionAsync(ServerType.Paper, "1.21.9");

        Assert.Equal("1.21.9", version);
        Assert.Equal("https://fill-data.papermc.io/v1/objects/abc123/paper-1.21.9-59.jar", url);
    }

    [Fact]
    public async Task Paper_resolve_looks_up_the_newest_version_when_none_is_specified()
    {
        const string versionsBody = """
            { "versions": { "26.2": ["26.2"] } }
            """;
        const string buildBody = """
            { "downloads": { "server:default": { "url": "https://fill-data.papermc.io/v1/objects/x/paper-26.2.jar" } } }
            """;
        var service = NewService(versionsBody, buildBody);

        var (version, url) = await service.ResolveVersionAsync(ServerType.Paper);

        Assert.Equal("26.2", version);
        Assert.EndsWith("paper-26.2.jar", url);
    }

    // ── Fabric ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Fabric_versions_include_only_stable_entries()
    {
        const string body = """
            [
              {"version": "26.3-snapshot-6", "stable": false},
              {"version": "26.2", "stable": true},
              {"version": "26.1", "stable": true}
            ]
            """;
        var service = NewService(body);

        var versions = await service.FetchVersionsAsync(ServerType.Fabric);

        Assert.Equal(["26.2", "26.1"], versions);
    }

    [Fact]
    public async Task Fabric_resolve_picks_the_latest_stable_loader_and_installer()
    {
        const string loaderBody = """
            [{"version":"0.19.3","stable":true},{"version":"0.19.2","stable":false}]
            """;
        const string installerBody = """
            [{"version":"1.1.2","stable":true},{"version":"1.1.1","stable":false}]
            """;
        var service = NewService(loaderBody, installerBody);

        var (version, url) = await service.ResolveVersionAsync(ServerType.Fabric, "1.21.9");

        Assert.Equal("1.21.9", version);
        Assert.Equal("https://meta.fabricmc.net/v2/versions/loader/1.21.9/0.19.3/1.1.2/server/jar", url);
    }

    // ── NeoForge ─────────────────────────────────────────────────────────

    [Fact]
    public async Task NeoForge_versions_are_read_newest_first_from_maven_metadata()
    {
        const string body = """
            <metadata>
              <versioning>
                <versions>
                  <version>20.2.12-beta</version>
                  <version>21.1.240</version>
                  <version>26.2.0.45-beta</version>
                </versions>
              </versioning>
            </metadata>
            """;
        var service = NewService(body);

        var versions = await service.FetchVersionsAsync(ServerType.NeoForge);

        Assert.Equal(["26.2.0.45-beta", "21.1.240", "20.2.12-beta"], versions);
    }

    [Fact]
    public async Task NeoForge_resolve_always_points_at_ServerStarterJar_regardless_of_version()
    {
        var service = NewService(); // explicit version supplied — no HTTP call expected

        var (version, url) = await service.ResolveVersionAsync(ServerType.NeoForge, "26.2.0.45-beta");

        Assert.Equal("26.2.0.45-beta", version);
        Assert.Equal(
            "https://github.com/neoforged/ServerStarterJar/releases/latest/download/server.jar", url);
    }

    [Fact]
    public async Task NeoForge_resolve_uses_the_newest_version_when_none_is_specified()
    {
        const string body = """
            <metadata><versioning><versions>
              <version>21.1.240</version>
              <version>26.2.0.45-beta</version>
            </versions></versioning></metadata>
            """;
        var service = NewService(body);

        var (version, url) = await service.ResolveVersionAsync(ServerType.NeoForge);

        Assert.Equal("26.2.0.45-beta", version);
        Assert.EndsWith("server.jar", url);
    }

    [Fact]
    public async Task NeoForge_lists_the_newest_builds_of_every_line_and_latest_is_never_a_backport()
    {
        var published = Enumerable.Range(1, 60).Select(i => $"26.2.0.{i}-beta")
            .Prepend("0.25w14craftmine.3-beta")
            .Append("21.1.240").Append("21.1.241"); // a fix for an old line, published last
        var body = "<metadata>" + string.Concat(published.Select(v => $"<version>{v}</version>")) + "</metadata>";
        var service = NewService(body, body);

        var versions = await service.FetchVersionsAsync(ServerType.NeoForge);
        var (latest, _) = await service.ResolveVersionAsync(ServerType.NeoForge);

        Assert.Equal(
            ["26.2.0.60-beta", "26.2.0.59-beta", "26.2.0.58-beta", "26.2.0.57-beta", "26.2.0.56-beta",
             "21.1.241", "21.1.240"], versions);
        Assert.Equal("26.2.0.60-beta", latest);
    }

    // ── The whole list ───────────────────────────────────────────────────

    [Fact]
    public async Task Older_Minecraft_versions_are_offered_too()
    {
        var names = Enumerable.Range(0, 60).Select(i => $"1.{99 - i}").ToList();
        var paper = $$"""{"versions":{"1":[{{string.Join(",", names.Select(n => $"\"{n}\""))}}]} }""";
        var fabric = "[" + string.Join(",", names.Select(n => $$"""{"version":"{{n}}","stable":true}""")) + "]";

        Assert.Equal(names, await NewService(paper).FetchVersionsAsync(ServerType.Paper));
        Assert.Equal(names, await NewService(fabric).FetchVersionsAsync(ServerType.Fabric));
    }

    [Fact]
    public async Task Vanilla_stops_at_the_oldest_version_the_panel_can_follow()
    {
        var body = """{"versions":[{"id":"1.7.2","type":"release"},{"id":"1.6.4","type":"release"},{"id":"1.0","type":"release"}]}""";

        Assert.Equal(["1.7.2"], await NewService(body).FetchVersionsAsync(ServerType.Vanilla));
    }

    [Fact]
    public async Task Paper_latest_is_a_release_even_when_a_pre_release_is_newer()
    {
        const string versionsBody = """{ "versions": { "26.5": ["26.5-rc-1"], "26.4": ["26.4.1"] } }""";
        const string buildBody = """{ "downloads": { "server:default": { "url": "https://x.test/p.jar" } } }""";

        var (version, _) = await NewService(versionsBody, buildBody).ResolveVersionAsync(ServerType.Paper);

        Assert.Equal("26.4.1", version);
    }

    // ── Manual types ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(ServerType.Spigot)]
    [InlineData(ServerType.Forge)]
    public async Task Resolving_a_manual_type_throws_NotSupported_without_any_http_call(ServerType type)
    {
        var handler = new StubHandler();
        var service = new ServerDownloadService(new HttpClient(handler), new DownloadService(new HttpClient(handler)));

        await Assert.ThrowsAsync<NotSupportedException>(() => service.ResolveVersionAsync(type));

        Assert.Empty(handler.Requests);
    }
}
