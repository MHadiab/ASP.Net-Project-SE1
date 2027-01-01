namespace Ledger_and_Inventory_Service.Entities;

public class AccountPermissionAudit
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
    public bool OldAllowed { get; set; }
    public bool NewAllowed { get; set; }
    public string? OldReason { get; set; }
    public string? NewReason { get; set; }
    public string Source { get; set; } = "";
    public string Actor { get; set; } = "";
    public string CorrelationId { get; set; } = "";
    public DateTimeOffset OccurredAt { get; set; }
}
