using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentsApi.Data;
using PaymentsApi.Domain;
using PaymentsApi.Messaging;

namespace PaymentsApi.Payments;

public class IdempotencyOptions
{
    public TimeSpan Ttl { get; set; } = TimeSpan.FromHours(24);
}

public enum CreatePaymentOutcome
{
    /// <summary>The payment was created by this request.</summary>
    Created,
    /// <summary>The key was seen before with the same body: the stored response is returned.</summary>
    Replayed,
    /// <summary>The key was seen before with a different body.</summary>
    KeyReusedWithDifferentBody,
    /// <summary>Another request with the same key finished first while this one was in flight.</summary>
    ConcurrentDuplicate
}

public record CreatePaymentResult(
    CreatePaymentOutcome Outcome,
    int StatusCode = 0,
    string? Body = null,
    Guid? PaymentId = null);

public class PaymentService(PaymentsDbContext db, TimeProvider clock, IOptions<IdempotencyOptions> options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<CreatePaymentResult> CreateAsync(
        string clientId, string idempotencyKey, CreatePaymentRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var requestHash = Hash(request);

        var existing = await FindAsync(clientId, idempotencyKey, ct);
        if (existing is not null && existing.ExpiresAt <= now)
        {
            // Expired keys are removed, so the same key can be used again after the TTL.
            // The comparison is done here and not in SQL to behave the same on every database provider.
            await db.IdempotencyRecords.Where(r => r.Id == existing.Id).ExecuteDeleteAsync(ct);
            existing = null;
        }

        if (existing is not null)
            return Resolve(existing, requestHash);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            AmountMinor = request.AmountMinor,
            Currency = request.Currency!.ToUpperInvariant(),
            Reference = request.Reference,
            Status = PaymentStatus.Created,
            CreatedAt = now,
            UpdatedAt = now
        };
        var body = JsonSerializer.Serialize(PaymentResponse.From(payment), Json);

        db.Payments.Add(payment);
        db.OutboxMessages.Add(OutboxEvents.Create(payment, now)); // same transaction as the payment
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            ClientId = clientId,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            ResponseStatusCode = StatusCodes.Status201Created,
            ResponseBody = body,
            PaymentId = payment.Id,
            CreatedAt = now,
            ExpiresAt = now + options.Value.Ttl
        });

        try
        {
            // Payment and idempotency record are saved in one transaction.
            // The unique (ClientId, IdempotencyKey) index lets exactly one concurrent request win.
            await db.SaveChangesAsync(ct);
            return new CreatePaymentResult(CreatePaymentOutcome.Created, StatusCodes.Status201Created, body, payment.Id);
        }
        catch (DbUpdateException)
        {
            // Provider-independent check: if the record exists now, we lost the race. Anything else is a real failure.
            db.ChangeTracker.Clear();
            var winner = await FindAsync(clientId, idempotencyKey, ct);
            if (winner is null) throw;

            return winner.RequestHash == requestHash
                ? new CreatePaymentResult(CreatePaymentOutcome.ConcurrentDuplicate)
                : new CreatePaymentResult(CreatePaymentOutcome.KeyReusedWithDifferentBody);
        }
    }

    public async Task<Payment?> GetAsync(string clientId, Guid id, CancellationToken ct) =>
        // Scoped by client: another client's payment looks exactly like a missing one.
        await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.ClientId == clientId, ct);

    private Task<IdempotencyRecord?> FindAsync(string clientId, string key, CancellationToken ct) =>
        db.IdempotencyRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ClientId == clientId && r.IdempotencyKey == key, ct);

    private static CreatePaymentResult Resolve(IdempotencyRecord record, string requestHash) =>
        record.RequestHash == requestHash
            ? new CreatePaymentResult(CreatePaymentOutcome.Replayed, record.ResponseStatusCode, record.ResponseBody, record.PaymentId)
            : new CreatePaymentResult(CreatePaymentOutcome.KeyReusedWithDifferentBody);

    /// <summary>Hash of the normalized request, so "usd" and "USD" count as the same body.</summary>
    internal static string Hash(CreatePaymentRequest request)
    {
        var normalized = JsonSerializer.Serialize(new
        {
            request.AmountMinor,
            Currency = request.Currency!.ToUpperInvariant(),
            Reference = request.Reference ?? string.Empty
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
