using System.Threading.Channels;

namespace PaymentsApi.Messaging;

public interface IEventPublisher
{
    Task PublishAsync(string messageId, string type, string body, CancellationToken ct);
}

public record BusMessage(string MessageId, string Type, string Body);

/// <summary>Local transport: a channel inside the process. Used by docker compose and tests, no Azure needed.</summary>
public class InMemoryEventBus : IEventPublisher
{
    private readonly Channel<BusMessage> _channel = Channel.CreateUnbounded<BusMessage>();

    public ChannelReader<BusMessage> Reader => _channel.Reader;

    public Task PublishAsync(string messageId, string type, string body, CancellationToken ct)
    {
        _channel.Writer.TryWrite(new BusMessage(messageId, type, body));
        return Task.CompletedTask;
    }

    public bool TryRequeue(BusMessage message) => _channel.Writer.TryWrite(message);
}
