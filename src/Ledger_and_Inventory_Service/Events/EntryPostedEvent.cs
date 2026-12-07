using System.Text.Json;
using Ledger_and_Inventory_Service.Entities;

namespace Ledger_and_Inventory_Service.Events;

public record EntryPostedLine(Guid AccountId, string Direction, long Amount);

public record EntryPostedData(Guid EntryId, long EntryNumber, string EntryType, Guid? ReferenceId,
    DateTime PostedAt, Guid? ReversesEntryId, string Currency, IReadOnlyList<EntryPostedLine> Lines);

public record EntryPostedEvent(Guid EventId, string EventType, int EventVersion, DateTime OccurredAt,
    string Producer, string CorrelationId, Guid AggregateId, EntryPostedData Data)
{
    public const string Exchange = "labbank.events";
    public const string RoutingKey = "ledger.EntryPosted";
    private static readonly JsonSerializerOptions Json = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static OutboxMessage Create(JournalEntry entry)
    {
        var envelope = new EntryPostedEvent(Guid.CreateVersion7(), "EntryPosted", 1,
            entry.PostedAt.UtcDateTime, "ledger", entry.CorrelationId, entry.Id,
            new EntryPostedData(entry.Id, entry.EntryNumber, entry.EntryType.ToString(),
                entry.ReferenceId, entry.PostedAt.UtcDateTime, entry.ReversesEntryId, entry.Currency,
                entry.Lines.OrderBy(line => line.LineNo).Select(line =>
                    new EntryPostedLine(line.AccountId, line.Direction.ToString(), line.Amount)).ToArray()));
        return new OutboxMessage
        {
            EventId = envelope.EventId, AggregateId = entry.Id, RoutingKey = RoutingKey,
            Payload = JsonSerializer.Serialize(envelope, Json), CreatedAt = entry.PostedAt
        };
    }
}
