using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentsApi.Data;
using PaymentsApi.Domain;
using PaymentsApi.Messaging;

namespace PaymentsApi.Webhooks;

public class WebhookOptions
{
    public string Secret { get; set; } = string.Empty;
    public TimeSpan Tolerance { get; set; } = TimeSpan.FromMinutes(5);
}

public record WebhookPayload(string? EventId, string? Type, Guid? PaymentId);

public enum WebhookOutcome { InvalidSignature, StaleTimestamp, BadPayload, Applied, Duplicate, Ignored, Conflict }

public class WebhookService(PaymentsDbContext db, TimeProvider clock, IOptions<WebhookOptions> options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, PaymentStatus> EventTargets = new()
    {
        ["payment.failed"] = PaymentStatus.Failed,
        ["payment.refunded"] = PaymentStatus.Refunded
    };

    public async Task<WebhookOutcome> ProcessAsync(string body, string? signatureHeader, CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();

        switch (WebhookSigner.Verify(signatureHeader, body, o.Secret, now, o.Tolerance))
        {
            case SignatureCheck.Valid: break;
            case SignatureCheck.Stale: return WebhookOutcome.StaleTimestamp;
            default: return WebhookOutcome.InvalidSignature;
        }

        WebhookPayload? payload;
        try { payload = JsonSerializer.Deserialize<WebhookPayload>(body, Json); }
        catch (JsonException) { return WebhookOutcome.BadPayload; }

        if (payload is not { EventId.Length: > 0 and <= 128, Type.Length: > 0, PaymentId: not null })
            return WebhookOutcome.BadPayload;

        // Unknown event types are acknowledged, not rejected, so the sender does not retry them forever.
        if (!EventTargets.TryGetValue(payload.Type, out var target))
            return WebhookOutcome.Ignored;

        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == payload.PaymentId, ct);
        if (payment is null)
            return WebhookOutcome.Ignored;

        var applied = PaymentStateMachine.CanTransition(payment.Status, target);
        if (applied)
        {
            payment.Status = target;
            payment.UpdatedAt = now.UtcDateTime;
            db.OutboxMessages.Add(OutboxEvents.Create(payment, payment.UpdatedAt));
        }

        db.WebhookEvents.Add(new WebhookEvent
        {
            Id = Guid.NewGuid(),
            EventId = payload.EventId,
            Type = payload.Type,
            PaymentId = payment.Id,
            Applied = applied,
            ReceivedAt = now.UtcDateTime
        });

        try
        {
            // The event row and the status change are saved together. The unique EventId makes a redelivery fail here.
            await db.SaveChangesAsync(ct);
            return applied ? WebhookOutcome.Applied : WebhookOutcome.Ignored;
        }
        catch (DbUpdateException ex)
        {
            db.ChangeTracker.Clear();
            var seen = await db.WebhookEvents.AnyAsync(w => w.EventId == payload.EventId, ct);
            if (seen) return WebhookOutcome.Duplicate;
            if (ex is DbUpdateConcurrencyException) return WebhookOutcome.Conflict;
            throw;
        }
    }
}
