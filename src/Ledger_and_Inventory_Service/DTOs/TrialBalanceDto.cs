namespace Ledger_and_Inventory_Service.DTOs;

public record TrialBalanceAccount(Guid AccountId, string AccountType,
    long TotalDebit, long TotalCredit, long Balance);

public record TrialBalanceResponse(DateOnly AsOfDate, long TotalDebit, long TotalCredit,
    bool IsBalanced, IReadOnlyList<TrialBalanceAccount> Accounts)
{
    public static TrialBalanceResponse FromAccounts(DateOnly date, IReadOnlyList<TrialBalanceAccount> accounts)
    {
        var debit = accounts.Sum(a => a.TotalDebit);
        var credit = accounts.Sum(a => a.TotalCredit);
        return new(date, debit, credit, debit == credit, accounts);
    }
}
