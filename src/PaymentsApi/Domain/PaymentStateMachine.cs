namespace PaymentsApi.Domain;

/// <summary>The only place that decides which payment status changes are allowed.</summary>
public static class PaymentStateMachine
{
    public static bool CanTransition(PaymentStatus from, PaymentStatus to) =>
        (from, to) is
            (PaymentStatus.Created, PaymentStatus.Authorized) or
            (PaymentStatus.Created, PaymentStatus.Failed) or
            (PaymentStatus.Authorized, PaymentStatus.Captured) or
            (PaymentStatus.Authorized, PaymentStatus.Failed) or
            (PaymentStatus.Captured, PaymentStatus.Refunded);
}
