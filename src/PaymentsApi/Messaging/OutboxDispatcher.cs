using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentsApi.Data;

namespace PaymentsApi.Messaging;

public class OutboxOptions
{
    public bool PublisherEnabled { get; set; } = true;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public int BatchSize { get; set; } = 50;
    /// <summary>How long a claimed message is reserved. If the instance dies, another one retries after this time.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Sends pending outbox rows to the bus. Delivery is at-least-once: if the process dies after the bus accepted
/// a message but before the row is marked, the message is sent again, so consumers must ignore duplicates.
/// </summary>
public class OutboxDispatcher(
    PaymentsDbContext db,
    IEventPublisher publisher,
    TimeProvider clock,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcher> logger)
{
    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;

        var candidates = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.ProcessedAt == null)
            .OrderBy(m => m.NextAttemptAt)
            .Take(o.BatchSize)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var message in candidates)
        {
            if (message.NextAttemptAt > now) continue;                              // backing off after a failure
            if (message.LockedUntil is not null && message.LockedUntil > now) continue; // another instance is sending it

            // Claim: only one instance can change ClaimToken from the value it saw.
            var token = Guid.NewGuid();
            var observed = message.ClaimToken;
            var leaseUntil = now + o.Lease;
            var claimed = await db.OutboxMessages
                .Where(x => x.Id == message.Id && x.ProcessedAt == null && x.ClaimToken == observed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ClaimToken, (Guid?)token)
                    .SetProperty(x => x.LockedUntil, (DateTime?)leaseUntil), ct);
            if (claimed == 0) continue;

            try
            {
                await publisher.PublishAsync(message.Id.ToString(), message.Type, message.Payload, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var attempts = message.Attempts + 1;
                var delay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempts)));
                var nextAttempt = now + delay;
                var error = Truncate($"{ex.GetType().Name}: {ex.Message}", 500);
                logger.LogWarning("Outbox message {Id} failed (attempt {Attempts}): {Type}", message.Id, attempts, ex.GetType().Name);

                await db.OutboxMessages.Where(x => x.Id == message.Id && x.ClaimToken == token)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Attempts, attempts)
                        .SetProperty(x => x.LastError, error)
                        .SetProperty(x => x.NextAttemptAt, nextAttempt)
                        .SetProperty(x => x.LockedUntil, (DateTime?)null), CancellationToken.None);
                continue;
            }

            await db.OutboxMessages.Where(x => x.Id == message.Id && x.ClaimToken == token)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ProcessedAt, (DateTime?)now)
                    .SetProperty(x => x.LockedUntil, (DateTime?)null), CancellationToken.None);
            sent++;
        }
        return sent;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

public class OutboxPublisherService(
    IServiceScopeFactory scopes,
    IOptions<OutboxOptions> options,
    ILogger<OutboxPublisherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Outbox dispatch failed: {Type}", ex.GetType().Name);
            }

            try { await Task.Delay(options.Value.PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
