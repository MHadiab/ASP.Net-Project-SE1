using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.BackgroundServices;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Testcontainers.PostgreSql;

namespace Ledger.Tests;

public class CaptureReceiptMigrationTests
{
    [Fact]
    public async Task Migrated_legacy_receipt_replays_and_survives_retention()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new AppDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20270101170000_AddDailyTrialBalance");
        var holdId = Guid.NewGuid();
        var request = new CaptureHoldRequest("INTERNAL", Guid.NewGuid(), null);
        var key = Guid.NewGuid().ToString();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            { HoldId = holdId, request.TransferType, request.DestinationAccountId, request.Description }))));
        var response = "{\"Hold\":{\"HoldId\":\"" + holdId + "\",\"Status\":\"CAPTURED\"},\"Entry\":{}}";
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO capture_receipts (key, request_hash, response_json) VALUES ({key}, {hash}, {response})");
        await migrator.MigrateAsync();

        var replay = await new CaptureService(db, new PostingService(db)).CaptureAsync(holdId, request, key, "migration-test");
        Assert.Equal(holdId, replay.Hold.HoldId);
        var saved = await db.Set<IdempotencyRecord>().SingleAsync(row => row.Operation == "capture" && row.Key == key);
        Assert.Equal(hash, saved.RequestHash);
        Assert.Equal(response, saved.ResponseJson);
        Assert.Equal(DateTimeOffset.MaxValue, saved.RetainUntil);
        await IdempotencyRetentionWorker.PruneBatchAsync(db, CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal(response, (await db.Set<IdempotencyRecord>().SingleAsync(row => row.Operation == "capture" && row.Key == key)).ResponseJson);
        var error = await Assert.ThrowsAsync<AppException>(() => new CaptureService(db, new PostingService(db))
            .CaptureAsync(holdId, request with { Description = "different" }, key, "migration-test"));
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", error.Code);
    }
}
