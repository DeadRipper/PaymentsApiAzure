namespace PaymentsApi.Domain;

/// <summary>
/// The stored outcome of the first request made with an idempotency key.
/// It is written in the same transaction as the payment, so a record exists only if the payment does.
/// </summary>
public class IdempotencyRecord
{
    public Guid Id { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    /// <summary>SHA-256 (hex) of the normalized request, used to detect a key reused with a different body.</summary>
    public string RequestHash { get; set; } = string.Empty;
    public int ResponseStatusCode { get; set; }
    public string ResponseBody { get; set; } = string.Empty;
    public Guid PaymentId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}
