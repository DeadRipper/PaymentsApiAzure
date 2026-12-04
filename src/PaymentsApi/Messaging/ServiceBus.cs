using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Options;

namespace PaymentsApi.Messaging;

public class ServiceBusOptions
{
    /// <summary>Fully qualified namespace, for example "my-bus.servicebus.windows.net". No connection string: access is by managed identity.</summary>
    public string Namespace { get; set; } = string.Empty;
    public string Queue { get; set; } = "payment-events";
}

public class ServiceBusEventPublisher : IEventPublisher, IAsyncDisposable
{
    private readonly ServiceBusSender _sender;

    public ServiceBusEventPublisher(ServiceBusClient client, IOptions<ServiceBusOptions> options) =>
        _sender = client.CreateSender(options.Value.Queue);

    public Task PublishAsync(string messageId, string type, string body, CancellationToken ct) =>
        _sender.SendMessageAsync(new ServiceBusMessage(body)
        {
            MessageId = messageId, // consumers deduplicate on it; the Basic tier has no broker-side duplicate detection
            Subject = type,
            ContentType = "application/json"
        }, ct);

    public ValueTask DisposeAsync() => _sender.DisposeAsync();
}

public class ServiceBusConsumerService(
    ServiceBusClient client,
    IOptions<ServiceBusOptions> options,
    IServiceScopeFactory scopes,
    ILogger<ServiceBusConsumerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var processor = client.CreateProcessor(options.Value.Queue, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false, // we decide: complete, abandon (retry) or dead-letter
            MaxConcurrentCalls = 4
        });

        processor.ProcessMessageAsync += async args =>
        {
            using var scope = scopes.CreateScope();
            try
            {
                var outcome = await scope.ServiceProvider.GetRequiredService<PaymentEventProcessor>()
                    .ProcessAsync(args.Message.MessageId, args.Message.Body.ToString(), args.CancellationToken);

                if (outcome == ProcessOutcome.Poison)
                    await args.DeadLetterMessageAsync(args.Message, "InvalidPayload", cancellationToken: args.CancellationToken);
                else
                    await args.CompleteMessageAsync(args.Message, args.CancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("Handling message {MessageId} failed: {Type}", args.Message.MessageId, ex.GetType().Name);
                // Redelivered until MaxDeliveryCount, then the broker moves it to the dead-letter queue.
                await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
            }
        };
        processor.ProcessErrorAsync += args =>
        {
            logger.LogError("Service Bus error from {Source}: {Type}", args.ErrorSource, args.Exception.GetType().Name);
            return Task.CompletedTask;
        };

        await processor.StartProcessingAsync(stoppingToken);
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
        await processor.StopProcessingAsync(CancellationToken.None);
    }
}
