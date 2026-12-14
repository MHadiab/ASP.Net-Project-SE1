namespace Ledger_and_Inventory_Service.Entities;

public class IdempotencyRecord
{
    public string Operation { get; set; } = "";
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string? ResponseJson { get; set; }
    public int StatusCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset RetainUntil { get; set; }
}
