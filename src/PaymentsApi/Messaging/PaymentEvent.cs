using System.Text.Json;
using PaymentsApi.Domain;

namespace PaymentsApi.Messaging;

/// <summary>The message contract. EventId equals the outbox row id and the bus message id.</summary>
public record PaymentEvent(
    Guid EventId,
    string Type,
    Guid PaymentId,
    string ClientId,
    long AmountMinor,
    string Currency,
    string Status,
    DateTime OccurredAt);

public static class OutboxEvents
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string TypeFor(PaymentStatus status) => $"payment.{status.ToString().ToLowerInvariant()}";

    /// <summary>Builds the outbox row for the payment's current status. Call it before SaveChanges.</summary>
    public static OutboxMessage Create(Payment payment, DateTime now)
    {
        var id = Guid.NewGuid();
        var evt = new PaymentEvent(id, TypeFor(payment.Status), payment.Id, payment.ClientId,
            payment.AmountMinor, payment.Currency, payment.Status.ToString(), now);
        return new OutboxMessage
        {
            Id = id,
            Type = evt.Type,
            PaymentId = payment.Id,
            Payload = JsonSerializer.Serialize(evt, Json),
            CreatedAt = now,
            NextAttemptAt = now
        };
    }
}
