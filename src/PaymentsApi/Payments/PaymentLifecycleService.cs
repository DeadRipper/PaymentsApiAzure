using Microsoft.EntityFrameworkCore;
using PaymentsApi.Data;
using PaymentsApi.Domain;
using PaymentsApi.Messaging;

namespace PaymentsApi.Payments;

public enum TransitionOutcome { Done, NotFound, InvalidState, Conflict, BankDeclined }

public record TransitionResult(TransitionOutcome Outcome, Payment? Payment = null, string? Detail = null);

public class PaymentLifecycleService(PaymentsDbContext db, IBankGateway bank, TimeProvider clock)
{
    public Task<TransitionResult> AuthorizeAsync(string clientId, Guid id, CancellationToken ct) =>
        ExecuteAsync(clientId, id, PaymentStatus.Authorized, bank.AuthorizeAsync, ct);

    public Task<TransitionResult> CaptureAsync(string clientId, Guid id, CancellationToken ct) =>
        ExecuteAsync(clientId, id, PaymentStatus.Captured, bank.CaptureAsync, ct);

    public Task<TransitionResult> RefundAsync(string clientId, Guid id, CancellationToken ct) =>
        ExecuteAsync(clientId, id, PaymentStatus.Refunded, bank.RefundAsync, ct);

    private async Task<TransitionResult> ExecuteAsync(
        string clientId, Guid id, PaymentStatus target,
        Func<Payment, CancellationToken, Task<BankResult>> callBank, CancellationToken ct)
    {
        // Scoped by client: another client's payment looks exactly like a missing one.
        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == id && p.ClientId == clientId, ct);
        if (payment is null)
            return new TransitionResult(TransitionOutcome.NotFound);

        var from = payment.Status;
        if (!PaymentStateMachine.CanTransition(from, target))
            return new TransitionResult(TransitionOutcome.InvalidState, Detail: $"Cannot move a payment from {from} to {target}.");

        var result = await callBank(payment, ct);

        PaymentStatus next;
        if (result.Success)
            next = target;
        else if (PaymentStateMachine.CanTransition(from, PaymentStatus.Failed))
            next = PaymentStatus.Failed; // a declined authorization or capture ends the payment
        else
            return new TransitionResult(TransitionOutcome.BankDeclined, Detail: result.Error); // e.g. declined refund: status unchanged

        payment.Status = next;
        payment.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        db.OutboxMessages.Add(OutboxEvents.Create(payment, payment.UpdatedAt)); // saved atomically with the status change

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request changed the status between our read and our write.
            return new TransitionResult(TransitionOutcome.Conflict, Detail: "The payment was changed by another request.");
        }

        return new TransitionResult(TransitionOutcome.Done, payment);
    }
}
