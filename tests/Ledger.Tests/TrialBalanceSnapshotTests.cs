using System.Data.Common;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class TrialBalanceSnapshotTests(PostgresTestFixture fixture)
    : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Report_uses_one_read_command_for_accounts_and_totals()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<AppDbContext>>();
        var probe = new CommandProbe();
        var observed = new DbContextOptionsBuilder<AppDbContext>(options)
            .AddInterceptors(probe).Options;
        await using var db = new AppDbContext(observed);

        var report = await new TrialBalanceService(db)
            .GetAsync(new DateOnly(2027, 1, 11), CancellationToken.None);

        var command = Assert.Single(probe.Commands);
        Assert.Equal(DbCommandMethod.ExecuteReader, command.Method);
        Assert.StartsWith("SELECT", command.Sql.TrimStart().ToUpperInvariant());
        Assert.Equal(report.Accounts.Sum(a => a.TotalDebit), report.TotalDebit);
        Assert.Equal(report.Accounts.Sum(a => a.TotalCredit), report.TotalCredit);
        Assert.Equal(report.TotalDebit == report.TotalCredit, report.IsBalanced);
    }

    private sealed class CommandProbe : DbCommandInterceptor
    {
        public List<(DbCommandMethod Method, string Sql)> Commands { get; } = new();

        public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
        {
            Commands.Add((eventData.ExecuteMethod, result.CommandText));
            return result;
        }
    }
}
