namespace PaymentsApi.Domain;

/// <summary>A bank event that has been received. The unique EventId is the deduplication key.</summary>
public class WebhookEvent
{
    public Guid Id { get; set; }
    public string EventId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public Guid PaymentId { get; set; }
    /// <summary>False when the event was valid but the payment could not move to the requested state.</summary>
    public bool Applied { get; set; }
    public DateTime ReceivedAt { get; set; }
}
