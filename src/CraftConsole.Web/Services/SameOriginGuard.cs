using Microsoft.Extensions.Primitives;

namespace CraftConsole.Web.Services;

/// <summary>
/// Tells the panel's own pages from other sites open in the same browser. The session cookie's
/// SameSite=Strict isn't enough: to a browser, another port on the same host is the same site.
/// </summary>
internal static class SameOriginGuard
{
    public static bool Allows(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            return true;

        // Sent by browsers over HTTPS and to localhost, and a page can't change it. "none" is
        // the user's own doing rather than a page's.
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && !StringValues.IsNullOrEmpty(site))
            return site == "same-origin" || site == "none";

        // Browsers send Origin with every cross-site request, so without one it isn't a browser.
        if (!request.Headers.TryGetValue("Origin", out var origin) || StringValues.IsNullOrEmpty(origin))
            return true;

        // A reverse proxy may replace Host and give the original in X-Forwarded-Host.
        return Uri.TryCreate(origin, UriKind.Absolute, out var from)
            && (Matches(request.Host, from) || Matches(new HostString(request.Headers["X-Forwarded-Host"].ToString()), from));
    }

    // Not the scheme: behind a proxy that ends TLS, the panel sees plain HTTP.
    private static bool Matches(HostString host, Uri origin)
        => host.HasValue
            && string.Equals(host.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
            && (host.Port ?? origin.Port) == origin.Port
            && (host.Port is not null || origin.IsDefaultPort);
}
