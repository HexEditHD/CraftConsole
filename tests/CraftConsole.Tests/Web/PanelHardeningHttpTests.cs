using System.Net;
using System.Text;
using CraftConsole.Web.Api;
using CraftConsole.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CraftConsole.Tests.Web;

[Collection(nameof(WebAppFactoryCollection))]
public sealed class PanelHardeningHttpTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "cc-hardening-test-" + Guid.NewGuid());
    private readonly WebApplicationFactory<Program> _factory;
    private readonly AuthService _auth;
    private readonly EventBroker _broker;

    public PanelHardeningHttpTests()
    {
        Directory.CreateDirectory(_dataDir);
        Environment.SetEnvironmentVariable(DataPath.EnvironmentVariable, _dataDir);
        _factory = new WebApplicationFactory<Program>();
        _auth = _factory.Services.GetRequiredService<AuthService>();
        _broker = _factory.Services.GetRequiredService<EventBroker>();
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable(DataPath.EnvironmentVariable, null);
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }

    private async Task<int> SetupAsync(string host, string? origin = null)
    {
        var body = Encoding.UTF8.GetBytes("""{"password":"first-password-123"}""");
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Request.Method = "POST";
            c.Request.Path = "/api/auth/setup";
            c.Request.Host = new HostString(host);
            c.Request.ContentType = "application/json";
            c.Request.ContentLength = body.Length;
            c.Request.Body = new MemoryStream(body);
            c.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            if (origin is not null) c.Request.Headers.Origin = origin;
        });
        return ctx.Response.StatusCode;
    }

    [Fact]
    public async Task Setup_is_refused_under_a_name_that_is_not_this_machines()
    {
        Assert.Equal(403, await SetupAsync("evil.example:5178", "http://evil.example:5178"));
        Assert.Equal(403, await SetupAsync("localhost.evil.example:5178"));
        Assert.False(_auth.IsConfigured);
    }

    [Theory]
    [InlineData("localhost:5178")]
    [InlineData("127.0.0.1:5178")]
    [InlineData("[::1]:5178")]
    public async Task Setup_works_on_this_machine(string host)
        => Assert.Equal(204, await SetupAsync(host, "http://" + host));

    [Fact]
    public async Task A_change_from_another_site_is_refused_despite_a_valid_session()
    {
        await _auth.SetupAdminAsync("admin-password-not-real");
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"{AuthApi.CookieName}={_auth.CreateSession(_auth.ListUsers()[0].Id)}");

        async Task<HttpStatusCode> ClearAsync(string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
            request.Headers.Add("Origin", origin);
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await ClearAsync("http://localhost:8123"));
        Assert.True((await client.GetAsync("/api/status")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await ClearAsync("http://localhost"));
    }

    private async Task<StreamReader> OpenEventsAsync(string token)
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        request.Headers.Add("Cookie", $"{AuthApi.CookieName}={token}");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        return new StreamReader(await response.Content.ReadAsStreamAsync());
    }

    /// <summary>Reads up to the given text, or to the end of the stream (Ended).</summary>
    private static async Task<(string Text, bool Ended)> ReadUntilAsync(StreamReader events, string text)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var seen = new StringBuilder();
        while (await events.ReadLineAsync(timeout.Token) is { } line)
        {
            seen.AppendLine(line);
            if (line.Contains(text)) return (seen.ToString(), false);
        }
        return (seen.ToString(), true);
    }

    [Theory]
    [InlineData("signed out")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    public async Task The_live_feed_ends_when_access_does(string how)
    {
        await _auth.SetupAdminAsync("admin-password-not-real");
        var (_, user) = await _auth.CreateUserAsync("op", "operator-password-123", Role.Operator);
        var token = _auth.CreateSession(user!.Id);
        using var events = await OpenEventsAsync(token);
        _broker.Publish("console", new { Message = "before" });
        Assert.False((await ReadUntilAsync(events, "before")).Ended);

        if (how == "signed out") _auth.RevokeSession(token);
        else if (how == "disabled") await _auth.SetEnabledAsync(user.Id, false);
        else await _auth.DeleteUserAsync(user.Id);
        _broker.Publish("console", new { Message = "after" });

        var (text, ended) = await ReadUntilAsync(events, "after");
        Assert.True(ended);
        Assert.DoesNotContain("after", text);
    }

    [Fact]
    public async Task An_operator_is_not_sent_what_only_admins_may_request()
    {
        await _auth.SetupAdminAsync("admin-password-not-real");
        var (_, user) = await _auth.CreateUserAsync("op", "operator-password-123", Role.Operator);
        using var forOperator = await OpenEventsAsync(_auth.CreateSession(user!.Id));
        using var forAdmin = await OpenEventsAsync(_auth.CreateSession(_auth.ListUsers()[0].Id));

        _broker.Publish("tasks", new { Tasks = "secret-task" });
        _broker.Publish("setup", new { Phase = "secret-setup" });
        _broker.Publish("console", new { Message = "last" });

        Assert.DoesNotContain("secret", (await ReadUntilAsync(forOperator, "last")).Text);
        var admin = (await ReadUntilAsync(forAdmin, "last")).Text;
        Assert.Contains("secret-task", admin);
        Assert.Contains("secret-setup", admin);
    }
}
