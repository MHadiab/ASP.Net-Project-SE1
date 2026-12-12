namespace Ledger_and_Inventory_Service.Services.Interfaces;

public interface IHoldExpiryService
{
    Task<int> ExpireBatchAsync(int batchSize, CancellationToken ct);
}