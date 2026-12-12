using Ledger_and_Inventory_Service.DTOs;

namespace Ledger_and_Inventory_Service.Services.Interfaces;

public interface IJournalService
{
    Task<JournalEntryResponse> GetAsync(Guid entryId, CancellationToken ct = default);
    Task<PagedJournalEntries> ListAsync(JournalQuery request, CancellationToken ct = default);
}
