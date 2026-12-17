using Ledger_and_Inventory_Service.DTOs;

namespace Ledger.Tests;

[Trait("Category", "Unit")]
public class TrialBalanceIntegrityTests
{
    [Fact]
    public void Empty_accounts_produce_a_balanced_zero_report()
    {
        var date = new DateOnly(2026, 12, 17);
        var report = TrialBalanceResponse.FromAccounts(date, Array.Empty<TrialBalanceAccount>());
        Assert.Equal(date, report.AsOfDate);
        Assert.Empty(report.Accounts);
        Assert.Equal(0L, report.TotalDebit);
        Assert.Equal(0L, report.TotalCredit);
        Assert.True(report.IsBalanced);
    }

    [Theory]
    [InlineData(90L, false)]
    [InlineData(100L, true)]
    [InlineData(110L, false)]
    public void Balance_depends_on_combined_turnover(long credit, bool expected)
    {
        var accounts = new[]
        {
            new TrialBalanceAccount(Guid.NewGuid(), "CUSTOMER", 100L, 0L, -100L),
            new TrialBalanceAccount(Guid.NewGuid(), "CUSTOMER", 0L, credit, credit)
        };
        var report = TrialBalanceResponse.FromAccounts(new DateOnly(2026, 12, 17), accounts);
        Assert.Equal(100L, report.TotalDebit);
        Assert.Equal(credit, report.TotalCredit);
        Assert.Equal(expected, report.IsBalanced);
    }
}
