using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PaymentsApi.Data;
using PaymentsApi.Domain;

namespace PaymentsApi.Messaging;

public enum ProcessOutcome { Done, Duplicate, Poison }

/// <summary>What the system does with a payment event (here: a log entry that stands in for a notification).</summary>
public interface IPaymentEventHandler
{
    Task HandleAsync(PaymentEvent evt, CancellationToken ct);
}

public class LoggingPaymentEventHandler(ILogger<LoggingPaymentEventHandler> logger) : IPaymentEventHandler
{
    public Task HandleAsync(PaymentEvent evt, CancellationToken ct)
    {
        logger.LogInformation("Payment {PaymentId}: {Type} (status {Status})", evt.PaymentId, evt.Type, evt.Status);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Consumer logic, independent of the transport. A message id that was already handled is ignored.
/// A message that cannot be understood is reported as poison so the transport can dead-letter it.
/// </summary>
public class PaymentEventProcessor(PaymentsDbContext db, IPaymentEventHandler handler, TimeProvider clock)
{
    public async Task<ProcessOutcome> ProcessAsync(string messageId, string body, CancellationToken ct)
    {
        PaymentEvent? evt;
        try { evt = JsonSerializer.Deserialize<PaymentEvent>(body, OutboxEvents.Json); }
        catch (JsonException) { return ProcessOutcome.Poison; }

        if (evt is null || evt.PaymentId == Guid.Empty || string.IsNullOrWhiteSpace(evt.Type) || string.IsNullOrWhiteSpace(messageId))
            return ProcessOutcome.Poison;

        if (await db.ProcessedMessages.AnyAsync(m => m.MessageId == messageId, ct))
            return ProcessOutcome.Duplicate;

        // Handle first, record afterwards: if the handler fails nothing is recorded and the message is retried.
        // If the process dies between the two steps the message is handled again, so handlers must be idempotent.
        await handler.HandleAsync(evt, ct);

        db.ProcessedMessages.Add(new ProcessedMessage { MessageId = messageId, ProcessedAt = clock.GetUtcNow().UtcDateTime });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A parallel copy of the same message won the race.
            db.ChangeTracker.Clear();
            if (await db.ProcessedMessages.AnyAsync(m => m.MessageId == messageId, ct))
                return ProcessOutcome.Duplicate;
            throw;
        }
        return ProcessOutcome.Done;
    }
}

public class InMemoryConsumerService(
    InMemoryEventBus bus,
    IServiceScopeFactory scopes,
    ILogger<InMemoryConsumerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var message in bus.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var outcome = await scope.ServiceProvider.GetRequiredService<PaymentEventProcessor>()
                        .ProcessAsync(message.MessageId, message.Body, stoppingToken);
                    if (outcome == ProcessOutcome.Poison)
                        logger.LogError("Message {MessageId} is invalid and was dropped", message.MessageId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError("Handling message {MessageId} failed ({Type}), requeueing", message.MessageId, ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    bus.TryRequeue(message);
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
