namespace Ledger_and_Inventory_Service.Entities;

public class OutboxMessage
{
    public Guid EventId { get; set; }
    public Guid AggregateId { get; set; }
    public string RoutingKey { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? QuarantinedAt { get; set; }
    public string? LastError { get; set; }
}
