using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class S3ContractTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<(Guid Source, Guid Destination, Guid Transfer)> SeedAsync()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        foreach (var accountId in new[] { source, destination })
            db.LedgerAccounts.Add(new LedgerAccount
            {
                Id = accountId, AccountType = AccountType.CUSTOMER, PostingAllowed = true,
                Balance = new AccountBalance { AccountId = accountId, BookBalance = accountId == source ? 100 : 0 }
            });
        await db.SaveChangesAsync();
        return (source, destination, Guid.NewGuid());
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string key, object body)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: Json);
        return await client.SendAsync(request);
    }

    private async Task<T> GetAsync<T>(string path)
    {
        using var client = fixture.Factory.CreateClient();
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_responses_are_recovered_and_full_reversal_is_atomic_and_replayable(bool blocked)
    {
        var seed = await SeedAsync();
        var holdKey = Guid.NewGuid().ToString();
        using var created = await PostAsync("/api/v1/holds", holdKey,
            new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), seed.Transfer, 600, null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var holdInquiry = await GetAsync<OperationInquiryResponse>(
            $"/api/v1/operations?operation=HOLD&idempotency_key={holdKey}");
        var hold = holdInquiry.Response.Deserialize<HoldResponse>(Json)!;
        Assert.Equal("ACTIVE", holdInquiry.Transfer!.State);
        var captureKey = Guid.NewGuid().ToString();
        using var captured = await PostAsync($"/api/v1/holds/{hold.HoldId}/capture", captureKey,
            new CaptureHoldRequest("INTERNAL", seed.Destination, "S3 recovery"));
        Assert.Equal(HttpStatusCode.OK, captured.StatusCode);
        var captureInquiry = await GetAsync<OperationInquiryResponse>(
            $"/api/v1/operations?operation=CAPTURE&idempotency_key={captureKey}");
        var capture = captureInquiry.Response.Deserialize<CaptureHoldResponse>(Json)!;
        Assert.Equal("CAPTURED", captureInquiry.Transfer!.State);
        Assert.Equal(2, captureInquiry.Transfer.Capture!.Lines.Count);
        if (blocked)
        {
            using var blockScope = fixture.Factory.Services.CreateScope();
            var blockDb = blockScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await blockDb.LedgerAccounts.Where(account => account.Id == seed.Source || account.Id == seed.Destination)
                .ExecuteUpdateAsync(update => update.SetProperty(account => account.PostingAllowed, false));
        }
        var reverseKey = Guid.NewGuid().ToString();
        var reverseBody = new ReverseEntryRequest("Transfer compensation", "S3-case", Guid.NewGuid().ToString(),
            capture.Entry.EntryId, new MoneyDto(80, "IRR"));
        using var reversed = await PostAsync($"/api/v1/journal-entries/{capture.Entry.EntryId}/reverse", reverseKey, reverseBody);
        Assert.Equal(HttpStatusCode.Created, reversed.StatusCode);
        var reversal = (await reversed.Content.ReadFromJsonAsync<JournalEntryResponse>(Json))!;
        Assert.Equal(capture.Entry.EntryId, reversal.ReversesEntryId);
        Assert.Equal("S3-case", reversal.CaseId);
        using var replay = await PostAsync($"/api/v1/journal-entries/{capture.Entry.EntryId}/reverse", reverseKey, reverseBody);
        Assert.Equal(await reversed.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        using var duplicate = await PostAsync($"/api/v1/journal-entries/{capture.Entry.EntryId}/reverse", Guid.NewGuid().ToString(), reverseBody);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var transfer = await GetAsync<TransferOperationResponse>($"/api/v1/transfers/{seed.Transfer}/operations");
        Assert.Equal("REVERSED", transfer.State);
        Assert.True(transfer.Capture!.IsReversed);
        Assert.Equal(2, transfer.Reversal!.Lines.Count);
        var reverseInquiry = await GetAsync<OperationInquiryResponse>(
            $"/api/v1/operations?operation=REVERSE&idempotency_key={reverseKey}");
        Assert.Equal("REVERSED", reverseInquiry.Transfer!.State);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(100, (await db.AccountBalances.SingleAsync(balance => balance.AccountId == seed.Source)).BookBalance);
        Assert.Equal(0, (await db.AccountBalances.SingleAsync(balance => balance.AccountId == seed.Destination)).BookBalance);
        Assert.Equal(1, await db.JournalEntries.CountAsync(entry => entry.ReversesEntryId == capture.Entry.EntryId));
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(message => message.AggregateId == reversal.EntryId));
    }

    [Fact]
    public async Task Competing_holds_with_different_keys_cannot_overreserve()
    {
        var seed = await SeedAsync();
        var requests = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => PostAsync("/api/v1/holds",
            Guid.NewGuid().ToString(), new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), Guid.NewGuid(), 600, null))));
        Assert.Single(requests, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Single(requests, response => response.StatusCode == HttpStatusCode.UnprocessableEntity);
        foreach (var response in requests) response.Dispose();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balance = await db.AccountBalances.SingleAsync(balance => balance.AccountId == seed.Source);
        Assert.Equal(80, balance.HeldAmount);
        Assert.Equal(100, balance.BookBalance);
        Assert.Equal(balance.HeldAmount, await db.Holds.Where(hold => hold.AccountId == seed.Source && hold.Status == HoldStatus.Active)
            .SumAsync(hold => hold.Amount));
    }

    [Fact]
    public async Task Release_replays_and_inquiry_reports_the_committed_state()
    {
        var seed = await SeedAsync();
        using var created = await PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), seed.Transfer, 600, null));
        var hold = (await created.Content.ReadFromJsonAsync<HoldResponse>(Json))!;
        var key = Guid.NewGuid().ToString();
        var body = new ReleaseHoldRequest("S3 compensation");
        using var released = await PostAsync($"/api/v1/holds/{hold.HoldId}/release", key, body);
        using var replay = await PostAsync($"/api/v1/holds/{hold.HoldId}/release", key, body);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        Assert.Equal(await released.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        var inquiry = await GetAsync<OperationInquiryResponse>($"/api/v1/operations?operation=RELEASE&idempotency_key={key}");
        Assert.Equal("RELEASED", inquiry.Transfer!.State);
        using var scope = fixture.Factory.Services.CreateScope();
        var balance = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AccountBalances
            .SingleAsync(balance => balance.AccountId == seed.Source);
        Assert.Equal(0, balance.HeldAmount);
        Assert.Equal(100, balance.BookBalance);
    }

    [Fact]
    public async Task Insufficient_reversal_has_no_effect_and_same_key_can_recover()
    {
        var seed = await SeedAsync();
        using var created = await PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), seed.Transfer, 600, null));
        var hold = (await created.Content.ReadFromJsonAsync<HoldResponse>(Json))!;
        using var captured = await PostAsync($"/api/v1/holds/{hold.HoldId}/capture", Guid.NewGuid().ToString(),
            new CaptureHoldRequest("INTERNAL", seed.Destination, null));
        var capture = (await captured.Content.ReadFromJsonAsync<CaptureHoldResponse>(Json))!;
        using var reserved = await PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Destination, new MoneyDto(40, "IRR"), Guid.NewGuid(), 600, null));
        var destinationHold = (await reserved.Content.ReadFromJsonAsync<HoldResponse>(Json))!;
        var key = Guid.NewGuid().ToString();
        var path = $"/api/v1/journal-entries/{capture.Entry.EntryId}/reverse";
        var body = new ReverseEntryRequest("Insufficient available balance", "case-2", Guid.NewGuid().ToString(),
            capture.Entry.EntryId, new MoneyDto(80, "IRR"));
        using var failed = await PostAsync(path, key, body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.JournalEntries.AnyAsync(entry => entry.ReversesEntryId == capture.Entry.EntryId));
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(record => record.Key == key));
            Assert.Equal(20, (await db.AccountBalances.SingleAsync(balance => balance.AccountId == seed.Source)).BookBalance);
            var destination = await db.AccountBalances.SingleAsync(balance => balance.AccountId == seed.Destination);
            Assert.Equal(80, destination.BookBalance);
            Assert.Equal(40, destination.HeldAmount);
        }
        using var released = await PostAsync($"/api/v1/holds/{destinationHold.HoldId}/release", Guid.NewGuid().ToString(),
            new ReleaseHoldRequest("Retry reverse"));
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        var competing = await Task.WhenAll(PostAsync(path, key, body), PostAsync(path, Guid.NewGuid().ToString(), body));
        Assert.Single(competing, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Single(competing, response => response.StatusCode == HttpStatusCode.Conflict);
        foreach (var response in competing) response.Dispose();
        using var finalScope = fixture.Factory.Services.CreateScope();
        Assert.Equal(1, await finalScope.ServiceProvider.GetRequiredService<AppDbContext>().JournalEntries
            .CountAsync(entry => entry.ReversesEntryId == capture.Entry.EntryId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Capture_release_and_new_hold_race_preserves_all_financial_invariants(int iteration)
    {
        var seed = await SeedAsync();
        using var created = await PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Source, new MoneyDto(60, "IRR"), seed.Transfer, 600, null));
        var hold = (await created.Content.ReadFromJsonAsync<HoldResponse>(Json))!;
        var releaseKey = Guid.NewGuid().ToString();
        var captureKey = Guid.NewGuid().ToString();
        var releaseBody = new ReleaseHoldRequest($"Race {iteration}");
        var captureBody = new CaptureHoldRequest("INTERNAL", seed.Destination, null);
        using var lockScope = fixture.Factory.Services.CreateScope();
        var lockDb = lockScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await lockDb.Database.BeginTransactionAsync();
        await lockDb.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM account_balances WHERE account_id = {seed.Source} FOR UPDATE");
        var captureTask = PostAsync($"/api/v1/holds/{hold.HoldId}/capture", captureKey, captureBody);
        var releaseTask = PostAsync($"/api/v1/holds/{hold.HoldId}/release", releaseKey, releaseBody);
        var newHoldTask = PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), Guid.NewGuid(), 600, null));
        var waiting = 0;
        for (var attempt = 0; attempt < 100 && waiting < 3; attempt++)
        {
            waiting = await lockDb.Database.SqlQueryRaw<int>("""
                SELECT count(DISTINCT pid)::int AS "Value" FROM pg_locks WHERE NOT granted
                """).SingleAsync();
            if (waiting < 3) await Task.Delay(25);
        }
        Assert.True(waiting >= 3, "All three requests must overlap while waiting for the account lock.");
        await transaction.CommitAsync();
        var responses = await Task.WhenAll(captureTask, releaseTask, newHoldTask).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(responses[0].StatusCode == HttpStatusCode.OK ^ responses[1].StatusCode == HttpStatusCode.OK);
        Assert.Contains(responses[0].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        Assert.Contains(responses[1].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        Assert.Contains(responses[2].StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.UnprocessableEntity });
        using var captureReplay = await PostAsync($"/api/v1/holds/{hold.HoldId}/capture", captureKey, captureBody);
        using var releaseReplay = await PostAsync($"/api/v1/holds/{hold.HoldId}/release", releaseKey, releaseBody);
        Assert.Equal(responses[0].StatusCode, captureReplay.StatusCode);
        Assert.Equal(responses[1].StatusCode, releaseReplay.StatusCode);
        foreach (var response in responses) response.Dispose();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balance = await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Source);
        Assert.InRange(balance.HeldAmount, 0, balance.BookBalance);
        Assert.Equal(balance.HeldAmount, await db.Holds.Where(row => row.AccountId == seed.Source && row.Status == HoldStatus.Active)
            .SumAsync(row => row.Amount));
        Assert.Equal(100, balance.BookBalance + (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Destination)).BookBalance);
        var finalHold = await db.Holds.SingleAsync(row => row.Id == hold.HoldId);
        Assert.Equal(finalHold.Status == HoldStatus.Captured ? 1 : 0,
            await db.JournalEntries.CountAsync(entry => entry.HoldId == hold.HoldId));
    }

    [Fact]
    public async Task Failed_release_rolls_back_reservation_and_receipt_then_retry_succeeds()
    {
        var seed = await SeedAsync();
        using var created = await PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), seed.Transfer, 600, null));
        var hold = (await created.Content.ReadFromJsonAsync<HoldResponse>(Json))!;
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION fail_s3_release() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.release_reason = 's3-inject-failure' THEN RAISE EXCEPTION 'Injected persistence failure'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER fail_s3_release BEFORE UPDATE ON holds FOR EACH ROW EXECUTE FUNCTION fail_s3_release();
            """);
        var key = Guid.NewGuid().ToString();
        var body = new ReleaseHoldRequest("s3-inject-failure");
        try
        {
            using var failed = await PostAsync($"/api/v1/holds/{hold.HoldId}/release", key, body);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal(80, (await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Source)).HeldAmount);
            Assert.Equal(HoldStatus.Active, (await db.Holds.AsNoTracking().SingleAsync(row => row.Id == hold.HoldId)).Status);
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(record => record.Key == key));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_s3_release ON holds; DROP FUNCTION fail_s3_release();");
        }
        using var recovered = await PostAsync($"/api/v1/holds/{hold.HoldId}/release", key, body);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Fact]
    public async Task Expiry_releases_reserved_funds_exactly_once()
    {
        var seed = await SeedAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balance = await db.AccountBalances.SingleAsync(balance => balance.AccountId == seed.Source);
        balance.HeldAmount = 30;
        var hold = new Hold { AccountId = seed.Source, Amount = 30, ReferenceId = seed.Transfer,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1), CorrelationId = "expiry-test" };
        db.Holds.Add(hold);
        await db.SaveChangesAsync();
        var expiry = scope.ServiceProvider.GetRequiredService<IHoldExpiryService>();
        Assert.True(await expiry.ExpireBatchAsync(1000, CancellationToken.None) >= 1);
        await expiry.ExpireBatchAsync(1000, CancellationToken.None);
        Assert.Equal(HoldStatus.Expired, (await db.Holds.AsNoTracking().SingleAsync(row => row.Id == hold.Id)).Status);
        Assert.Equal(0, (await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Source)).HeldAmount);
    }

    [Theory]
    [InlineData("HOLD")]
    [InlineData("CAPTURE")]
    [InlineData("RELEASE")]
    [InlineData("REVERSE")]
    public async Task Inquiry_waits_for_an_inflight_key_before_returning_missing(string operation)
    {
        var key = Guid.NewGuid().ToString();
        var scopeName = operation switch { "HOLD" => "create-hold", "CAPTURE" => "capture",
            "RELEASE" => "release-hold", _ => "reverse-journal" };
        var lockKey = operation == "CAPTURE" ? key : scopeName + ":" + key;
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))");
        using var client = fixture.Factory.CreateClient();
        var inquiry = client.GetAsync($"/api/v1/operations?operation={operation}&idempotency_key={key}");
        var waiting = false;
        for (var attempt = 0; attempt < 100 && !waiting; attempt++)
        {
            waiting = await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS(SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted) AS "Value"
                """).SingleAsync();
            if (!waiting) await Task.Delay(25);
        }
        Assert.True(waiting);
        Assert.False(inquiry.IsCompleted);
        await transaction.RollbackAsync();
        using var response = await inquiry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task External_capture_and_reverse_are_exposed_in_transfer_inquiry()
    {
        var seed = await SeedAsync();
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.LedgerAccounts.AnyAsync(account => account.SystemCode == SystemAccountCode.CLEARING))
            {
                var clearing = Guid.NewGuid();
                db.LedgerAccounts.Add(new LedgerAccount { Id = clearing, AccountType = AccountType.SYSTEM,
                    SystemCode = SystemAccountCode.CLEARING, PostingAllowed = true,
                    Balance = new AccountBalance { AccountId = clearing } });
                await db.SaveChangesAsync();
            }
        }
        using var created = await PostAsync("/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(seed.Source, new MoneyDto(80, "IRR"), seed.Transfer, 600, null));
        var hold = (await created.Content.ReadFromJsonAsync<HoldResponse>(Json))!;
        using var captured = await PostAsync($"/api/v1/holds/{hold.HoldId}/capture", Guid.NewGuid().ToString(),
            new CaptureHoldRequest("EXTERNAL", null, null));
        Assert.Equal(HttpStatusCode.OK, captured.StatusCode);
        var capture = (await captured.Content.ReadFromJsonAsync<CaptureHoldResponse>(Json))!;
        Assert.Equal("TRANSFER_EXTERNAL", capture.Entry.EntryType);
        using var reversed = await PostAsync($"/api/v1/journal-entries/{capture.Entry.EntryId}/reverse", Guid.NewGuid().ToString(),
            new ReverseEntryRequest("External settlement rejected", "case-3", Guid.NewGuid().ToString(),
                capture.Entry.EntryId, new MoneyDto(80, "IRR")));
        Assert.Equal(HttpStatusCode.Created, reversed.StatusCode);
        var reversal = (await reversed.Content.ReadFromJsonAsync<JournalEntryResponse>(Json))!;
        using var reverseAgain = await PostAsync($"/api/v1/journal-entries/{reversal.EntryId}/reverse", Guid.NewGuid().ToString(),
            new ReverseEntryRequest("Cannot reverse a reversal", "case-4", Guid.NewGuid().ToString(),
                reversal.EntryId, new MoneyDto(80, "IRR")));
        Assert.Equal(HttpStatusCode.Conflict, reverseAgain.StatusCode);
        var transfer = await GetAsync<TransferOperationResponse>($"/api/v1/transfers/{seed.Transfer}/operations");
        Assert.Equal("REVERSED", transfer.State);
        Assert.Equal(capture.Entry.EntryId, transfer.Reversal!.ReversesEntryId);
    }

    [Fact]
    public async Task Expired_and_rotated_tokens_have_explicit_access_results()
    {
        var oldToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var newToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var expiredToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var authenticated = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?> { ["ServiceAuth:Enabled"] = "true" };
            var tokens = new[] { oldToken, newToken, expiredToken };
            for (var index = 0; index < tokens.Length; index++)
            {
                settings[$"ServiceAuth:Clients:{index}:ClientId"] = "S3";
                settings[$"ServiceAuth:Clients:{index}:TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tokens[index])));
                settings[$"ServiceAuth:Clients:{index}:Scopes:0"] = "ledger.read";
            }
            settings["ServiceAuth:Clients:2:ExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
            config.AddInMemoryCollection(settings);
        }));
        using var client = authenticated.CreateClient();
        foreach (var token in new[] { oldToken, newToken })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/transfers/{Guid.NewGuid()}/operations")).StatusCode);
            using var denied = await client.PostAsJsonAsync("/api/v1/holds", new { });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", expiredToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/v1/transfers/{Guid.NewGuid()}/operations")).StatusCode);
    }

    [Fact]
    public async Task Bearer_credentials_enforce_scopes_and_keep_health_public()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var authenticated = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceAuth:Enabled"] = "true", ["ServiceAuth:Clients:0:ClientId"] = "S3",
                ["ServiceAuth:Clients:0:TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                ["ServiceAuth:Clients:0:Scopes:0"] = "ledger.read",
                ["ServiceAuth:Clients:0:Scopes:1"] = "ledger.holds",
                ["ServiceAuth:Clients:0:Scopes:2"] = "ledger.reverse"
            })));
        using var client = authenticated.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        using var anonymous = await client.GetAsync($"/api/v1/holds/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("application/problem+json", anonymous.Content.Headers.ContentType!.MediaType);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/holds/{Guid.NewGuid()}")).StatusCode);
        using var forbidden = await client.PostAsJsonAsync("/api/v1/journal-entries", new { });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('x', 40));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/v1/holds/{Guid.NewGuid()}")).StatusCode);
    }
}
