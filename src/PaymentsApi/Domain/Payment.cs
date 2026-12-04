namespace PaymentsApi.Domain;

public enum PaymentStatus
{
    Created,
    Authorized,
    Captured,
    Failed,
    Refunded
}

public class Payment
{
    public Guid Id { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public PaymentStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
