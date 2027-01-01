using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ledger_and_Inventory_Service.Events;

public class OutboxDispatcher(AppDbContext db, IEventPublisher publisher, ILogger<OutboxDispatcher> logger,
    IOptions<OutboxOptions>? options = null)
{
    public async Task<bool> DispatchNextAsync(CancellationToken ct)
    {
        var settings = options?.Value ?? new OutboxOptions();
        var leaseId = Guid.NewGuid();
        var leaseUntil = DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(1000, settings.PublishTimeoutMs) + 30000);
        var claimed = await db.Set<OutboxMessage>().FromSqlInterpolated($"""
            UPDATE outbox SET lease_id = {leaseId}, lease_until = {leaseUntil}
            WHERE event_id = (
                SELECT event_id FROM outbox
                WHERE published_at IS NULL AND quarantined_at IS NULL
                  AND (next_attempt_at IS NULL OR next_attempt_at <= now())
                  AND (lease_until IS NULL OR lease_until <= now())
                ORDER BY created_at, event_id LIMIT 1 FOR UPDATE SKIP LOCKED
            ) RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        var message = claimed.SingleOrDefault();
        if (message is null) return false;

        try
        {
            await publisher.PublishAsync(message, ct);
            var publishedAt = DateTimeOffset.UtcNow;
            var updated = await db.Set<OutboxMessage>().Where(row => row.EventId == message.EventId && row.LeaseId == leaseId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.PublishedAt, publishedAt)
                    .SetProperty(row => row.LeaseId, (Guid?)null)
                    .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null), ct);
            if (updated != 1)
                logger.LogWarning("Outbox lease expired before recording delivery of {EventId}; delivery may repeat", message.EventId);
            else
                logger.LogInformation("Published {EventId} on {RoutingKey} for {AggregateId}",
                    message.EventId, message.RoutingKey, message.AggregateId);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            var attempts = message.AttemptCount + 1;
            var delay = Math.Min(Math.Max(1, settings.RetryMaxDelayMs),
                Math.Max(1, settings.RetryBaseDelayMs) * Math.Pow(2, Math.Min(attempts - 1, 20)));
            var now = DateTimeOffset.UtcNow;
            var quarantine = attempts >= Math.Max(1, settings.MaxAttempts);
            await db.Set<OutboxMessage>().Where(row => row.EventId == message.EventId && row.LeaseId == leaseId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.AttemptCount, attempts)
                    .SetProperty(row => row.NextAttemptAt, now.AddMilliseconds(delay))
                    .SetProperty(row => row.QuarantinedAt, quarantine ? now : (DateTimeOffset?)null)
                    .SetProperty(row => row.LastError, error.GetType().Name)
                    .SetProperty(row => row.LeaseId, (Guid?)null)
                    .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null), CancellationToken.None);
            if (quarantine)
                logger.LogError("Outbox event {EventId} quarantined after {AttemptCount} attempts; operator requeue required",
                    message.EventId, attempts);
            else
                logger.LogWarning("Outbox event {EventId} failed attempt {AttemptCount}; retry scheduled",
                    message.EventId, attempts);
            throw;
        }
    }
}
