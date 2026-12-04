namespace PaymentsApi.Domain;

/// <summary>
/// An event waiting to be sent to the message bus. It is saved in the same transaction as the change that
/// caused it, so an event exists if and only if the change was committed.
/// </summary>
public class OutboxMessage
{
    public Guid Id { get; set; }
    public string Type { get; set; } = string.Empty;
    public Guid PaymentId { get; set; }
    public string Payload { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime NextAttemptAt { get; set; }
    /// <summary>Set by the dispatcher instance that is sending this message, so two instances do not send it twice.</summary>
    public Guid? ClaimToken { get; set; }
    public DateTime? LockedUntil { get; set; }
}

/// <summary>Consumer-side record of a handled message id (the "inbox"), used to ignore redelivered messages.</summary>
public class ProcessedMessage
{
    public string MessageId { get; set; } = string.Empty;
    public DateTime ProcessedAt { get; set; }
}
