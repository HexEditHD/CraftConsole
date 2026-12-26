namespace CraftConsole.Infrastructure.Http;

/// <summary>
/// Reports a site that doesn't answer as the network error it is. HttpClient reports it as a
/// cancellation, which callers take for the user giving up, or don't expect at all. Only the
/// wait for a response is limited; a download may then take as long as it needs.
/// </summary>
public sealed class TimeoutHandler(HttpMessageHandler inner, TimeSpan responseTimeout) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(responseTimeout);
        try
        {
            return await base.SendAsync(request, limit.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException(
                $"{request.RequestUri?.Host} did not respond. Check this machine's internet connection.", ex);
        }
    }
}
