using Ledger_and_Inventory_Service.DTOs;

namespace Ledger_and_Inventory_Service.Services.Interfaces;

public interface IHoldQueryService
{
    Task<PagedHoldsResponse> ListAsync(HoldListQuery query, CancellationToken ct);
}
