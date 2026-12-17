using System.Data.Common;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Ledger.Tests;

[Trait("Category", "Unit")]
public class TrialBalanceAvailabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transient_failure_maps_to_service_unavailable(bool wrapped)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Pooling=false")
            .AddInterceptors(new Outage(wrapped)).Options;
        await using var db = new AppDbContext(options);
        var service = new TrialBalanceService(db);
        var error = await Assert.ThrowsAsync<AppException>(() =>
            service.GetAsync(new DateOnly(2026, 12, 17), CancellationToken.None));
        Assert.Equal(503, error.Status);
        Assert.Equal("SERVICE_UNAVAILABLE", error.Code);
    }

    private sealed class Outage(bool wrapped) : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            var failure = new NpgsqlException("Injected database outage", new TimeoutException());
            if (wrapped) throw new InvalidOperationException("Transient failure", failure);
            throw failure;
        }
    }
}
