namespace Ledger_and_Inventory_Service.Entities;

public class AccountRegistrationKey
{
    public string Key { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}