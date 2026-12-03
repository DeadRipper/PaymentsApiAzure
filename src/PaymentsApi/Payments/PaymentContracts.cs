using PaymentsApi.Domain;

namespace PaymentsApi.Payments;

public record CreatePaymentRequest(long AmountMinor, string? Currency, string? Reference);

public record PaymentResponse(
    Guid Id,
    long AmountMinor,
    string Currency,
    string? Reference,
    string Status,
    DateTime CreatedAt)
{
    public static PaymentResponse From(Payment p) =>
        new(p.Id, p.AmountMinor, p.Currency, p.Reference, p.Status.ToString(), p.CreatedAt);
}
