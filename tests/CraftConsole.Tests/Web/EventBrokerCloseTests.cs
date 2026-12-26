using CraftConsole.Web.Services;
using Xunit;

namespace CraftConsole.Tests.Web;

public class EventBrokerCloseTests
{
    [Fact]
    public async Task Close_delivers_what_is_queued_and_then_ends_the_stream()
    {
        var broker = new EventBroker();
        var (reader, subscription) = broker.Subscribe();
        using var _ = subscription;
        broker.Publish("status", new { Status = "Stopped" });

        broker.Close();

        List<string> received = [];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var payload in reader.ReadAllAsync(timeout.Token)) received.Add(payload.Event);
        Assert.Equal(["status"], received);
    }

    [Fact]
    public async Task A_stream_opened_after_Close_ends_at_once()
    {
        var broker = new EventBroker();
        broker.Close();

        var (reader, subscription) = broker.Subscribe();
        using var _ = subscription;

        Assert.False(await reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
