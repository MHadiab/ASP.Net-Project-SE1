using Ledger_and_Inventory_Service.Entities;

namespace Ledger_and_Inventory_Service.Events;

public interface IEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}
