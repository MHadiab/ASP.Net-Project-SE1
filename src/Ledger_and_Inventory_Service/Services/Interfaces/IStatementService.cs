using Ledger_and_Inventory_Service.DTOs;

namespace Ledger_and_Inventory_Service.Services.Interfaces;

public interface IStatementService
{
    Task<StatementResponse> GetAsync(Guid accountId, StatementQuery query, CancellationToken ct);
}