using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Ledger_and_Inventory_Service.Events;

public class OutboxDispatcher(AppDbContext db, IEventPublisher publisher, ILogger<OutboxDispatcher> logger)
{
    public async Task<bool> DispatchNextAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var message = (await db.Set<OutboxMessage>().FromSqlRaw("""
            SELECT * FROM outbox WHERE published_at IS NULL
            ORDER BY created_at, event_id LIMIT 1 FOR UPDATE SKIP LOCKED
            """).AsTracking().ToListAsync(ct)).SingleOrDefault();
        if (message is null) return false;
        using var envelope = JsonDocument.Parse(message.Payload);
        var correlationId = envelope.RootElement.GetProperty("correlation_id").GetString();

        try
        {
            await publisher.PublishAsync(message, ct);
            message.PublishedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            logger.LogInformation("Published {EventId} on {RoutingKey} for {AggregateId}, correlation {CorrelationId}",
                message.EventId, message.RoutingKey, message.AggregateId, correlationId);
            return true;
        }
        catch
        {
            logger.LogWarning("Event {EventId} for {AggregateId} remains pending, correlation {CorrelationId}",
                message.EventId, message.AggregateId, correlationId);
            throw;
        }
    }
}
