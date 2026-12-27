using CraftConsole.Infrastructure.Http;
using Xunit;

namespace CraftConsole.Tests.Setup;

public class TimeoutHandlerTests
{
    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task A_site_that_does_not_answer_is_a_network_error()
    {
        var http = new HttpClient(new TimeoutHandler(new Silent(), TimeSpan.FromMilliseconds(50)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("https://api.x.test/a"));

        Assert.Contains("api.x.test did not respond", ex.Message);
    }

    [Fact]
    public async Task Cancelling_is_still_a_cancellation()
    {
        var http = new HttpClient(new TimeoutHandler(new Silent(), TimeSpan.FromMinutes(1)));
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => http.GetAsync("https://api.x.test/a", cts.Token));
    }
}
