using PaymentsApi.Domain;

namespace PaymentsApi.Payments;

public record BankResult(bool Success, string? Reference = null, string? Error = null);

/// <summary>The boundary to a bank. Only a fake sandbox implementation exists; no real bank is integrated.</summary>
public interface IBankGateway
{
    Task<BankResult> AuthorizeAsync(Payment payment, CancellationToken ct);
    Task<BankResult> CaptureAsync(Payment payment, CancellationToken ct);
    Task<BankResult> RefundAsync(Payment payment, CancellationToken ct);
}

/// <summary>
/// Deterministic sandbox, similar to the magic test numbers of real providers.
/// Amounts (minor units) ending in 51 decline authorization, 53 decline capture, 55 decline refund.
/// </summary>
public class FakeBankGateway : IBankGateway
{
    public Task<BankResult> AuthorizeAsync(Payment payment, CancellationToken ct) => Run(payment, 51, "auth");
    public Task<BankResult> CaptureAsync(Payment payment, CancellationToken ct) => Run(payment, 53, "cap");
    public Task<BankResult> RefundAsync(Payment payment, CancellationToken ct) => Run(payment, 55, "ref");

    private static Task<BankResult> Run(Payment payment, int declineSuffix, string prefix) =>
        Task.FromResult(payment.AmountMinor % 100 == declineSuffix
            ? new BankResult(false, Error: "Declined by the sandbox bank.")
            : new BankResult(true, Reference: $"{prefix}_{Guid.NewGuid():N}"));
}
