using CraftConsole.Web.Services;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace CraftConsole.Tests.Web;

public class SameOriginGuardTests
{
    private static bool Allows(string method, string host, string? origin = null, string? site = null, string? forwardedHost = null)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = method;
        request.Host = new HostString(host);
        if (origin is not null) request.Headers.Origin = origin;
        if (site is not null) request.Headers["Sec-Fetch-Site"] = site;
        if (forwardedHost is not null) request.Headers["X-Forwarded-Host"] = forwardedHost;
        return SameOriginGuard.Allows(request);
    }

    [Theory]
    [InlineData("localhost:5178", "https://localhost:5178", "same-origin")]
    [InlineData("localhost:5178", "http://localhost:5178", null)]
    [InlineData("LOCALHOST:5178", "http://localhost:5178", null)]
    [InlineData("[::1]:5178", "http://[::1]:5178", null)]
    [InlineData("panel.example", "https://panel.example", null)]      // proxy ending TLS
    [InlineData("panel.example:443", "https://panel.example", null)]
    [InlineData("localhost:5178", null, null)]                        // not a browser
    [InlineData("localhost:5178", null, "none")]
    [InlineData("127.0.0.1:5178", "https://panel.example", "same-origin")] // proxy that replaces Host
    public void The_panels_own_requests_are_allowed(string host, string? origin, string? site)
        => Assert.True(Allows("POST", host, origin, site));

    [Theory]
    [InlineData("http://localhost:8123", "same-site")]
    [InlineData("http://localhost:8123", null)] // plain HTTP, where there is no Sec-Fetch-Site
    [InlineData("http://localhost", null)]
    [InlineData("https://evil.example", "cross-site")]
    [InlineData("https://evil.example", null)]
    [InlineData("null", null)]
    [InlineData("null", "cross-site")]
    public void Another_sites_requests_are_refused(string origin, string? site)
    {
        foreach (var method in new[] { "POST", "PUT", "DELETE", "PATCH" })
            Assert.False(Allows(method, "localhost:5178", origin, site));
    }

    [Fact]
    public void A_proxy_that_replaces_Host_can_name_the_original()
    {
        Assert.False(Allows("POST", "127.0.0.1:5178", "https://panel.example"));
        Assert.True(Allows("POST", "127.0.0.1:5178", "https://panel.example", forwardedHost: "panel.example"));
        Assert.False(Allows("POST", "127.0.0.1:5178", "https://evil.example", forwardedHost: "panel.example"));
    }

    [Fact]
    public void Reading_is_left_to_the_browsers_own_rules()
        => Assert.True(Allows("GET", "localhost:5178", "https://evil.example", "cross-site"));
}
