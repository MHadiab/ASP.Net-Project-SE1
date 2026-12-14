namespace Ledger_and_Inventory_Service.Entities;

public class HoldExpiryOptions
{
    public int IntervalSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 100;
}