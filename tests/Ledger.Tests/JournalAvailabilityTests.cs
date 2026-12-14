using System.Data.Common;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Ledger.Tests;

[Trait("Category", "Unit")]
public class JournalAvailabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transient_database_failure_returns_service_unavailable(bool list)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused")
            .AddInterceptors(new UnavailableConnection()).Options;
        await using var db = new AppDbContext(options);
        var journal = new JournalService(db);
        var error = await Assert.ThrowsAsync<AppException>(async () =>
        {
            if (list) await journal.ListAsync(new JournalQuery());
            else await journal.GetAsync(Guid.NewGuid());
        });
        Assert.Equal(503, error.Status);
        Assert.Equal("SERVICE_UNAVAILABLE", error.Code);
    }

    private sealed class UnavailableConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            throw new NpgsqlException("Injected database outage", new TimeoutException());
    }
}
