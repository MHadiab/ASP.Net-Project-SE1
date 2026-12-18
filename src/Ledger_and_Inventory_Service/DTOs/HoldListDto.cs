namespace Ledger_and_Inventory_Service.DTOs;

// فیلترهای فهرست Holdها (GET /api/v1/holds). همه اختیاری‌اند.
public record HoldListQuery(Guid? AccountId, string? Status, Guid? TransferId, int Limit = 50, string? Cursor = null);

// قرارداد OpenAPI: PagedHolds
public record PagedHoldsResponse(IReadOnlyList<HoldResponse> Items, string? NextCursor);
