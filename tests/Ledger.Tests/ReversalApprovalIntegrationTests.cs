using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Headers;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Hosting;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class ReversalApprovalIntegrationTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<(Guid EntryId, Guid Source, Guid Destination)> SeedAsync(
        JournalEntryType entryType = JournalEntryType.TRANSFER_INTERNAL)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount { Id = source, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = source, BookBalance = 100 } },
            new LedgerAccount { Id = destination, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = destination } });
        await db.SaveChangesAsync();
        var entry = await new PostingService(db).PostAsync(new JournalEntry
        {
            EntryType = entryType, ReferenceType = "TRANSFER", ReferenceId = Guid.NewGuid(),
            Description = "Approval test", CorrelationId = "approval-test", CreatedBy = "tests",
            Lines = [new JournalLine { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 80 },
                new JournalLine { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 80 }]
        });
        return (entry.Id, source, destination);
    }

    private async Task<HttpResponseMessage> ReverseAsync(Guid entryId, string key, ReverseEntryRequest body)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/journal-entries/{entryId}/reverse");
        request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: Json);
        return await client.SendAsync(request);
    }

    private static ReverseEntryRequest Body(Guid entryId, string approval) =>
        new("Correction", "case-1", approval, entryId, new MoneyDto(80, "IRR"));

    [Fact]
    public async Task Slow_approval_does_not_lock_account_balances_and_replay_does_not_call_s6()
    {
        var seed = await SeedAsync();
        var approval = Guid.NewGuid().ToString();
        var key = Guid.NewGuid().ToString();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Factory.Approvals.Started[approval] = started;
        fixture.Factory.Approvals.Continue[approval] = continuation;
        var request = ReverseAsync(seed.EntryId, key, Body(seed.EntryId, approval));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE account_balances SET balance_book = balance_book WHERE account_id = {seed.Source}
                """, timeout.Token);
        }
        finally
        {
            continuation.TrySetResult();
            fixture.Factory.Approvals.Started.TryRemove(approval, out _);
            fixture.Factory.Approvals.Continue.TryRemove(approval, out _);
        }
        using var response = await request;
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        fixture.Factory.Approvals.Reject[approval] = true;
        try
        {
            using var replay = await ReverseAsync(seed.EntryId, key, Body(seed.EntryId, approval));
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            Assert.Equal(await response.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        }
        finally { fixture.Factory.Approvals.Reject.TryRemove(approval, out _); }
    }

    [Fact]
    public async Task Consumed_approval_remains_recoverable_when_posting_has_insufficient_funds()
    {
        var seed = await SeedAsync();
        var approval = Guid.NewGuid().ToString();
        var key = Guid.NewGuid().ToString();
        var body = Body(seed.EntryId, approval);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE account_balances SET balance_book = 0 WHERE account_id = {seed.Destination}
            """);
        using var failed = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<ReversalApprovalService>().GetPendingAsync(default),
            row => row.IdempotencyKey == key && row.LastFailureCode == "INSUFFICIENT_FUNDS");
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == seed.EntryId));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE account_balances SET balance_book = 80 WHERE account_id = {seed.Destination}
            """);
        using var retried = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.Single(await db.JournalEntries.Where(row => row.ReversesEntryId == seed.EntryId).ToListAsync());
    }

    [Theory]
    [InlineData(JournalEntryType.TRANSFER_INTERNAL)]
    [InlineData(JournalEntryType.TRANSFER_EXTERNAL)]
    public async Task Rejected_approval_rolls_back_and_retry_publishes_one_linked_reversal_event(JournalEntryType entryType)
    {
        var seed = await SeedAsync(entryType);
        var key = Guid.NewGuid().ToString();
        var approval = Guid.NewGuid().ToString();
        var body = Body(seed.EntryId, approval);
        fixture.Factory.Approvals.Reject[approval] = true;

        using (var rejected = await ReverseAsync(seed.EntryId, key, body))
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var original = await db.JournalEntries.AsNoTracking().Include(row => row.Lines)
            .SingleAsync(row => row.Id == seed.EntryId);
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(row => row.AggregateId == seed.EntryId));
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM outbox WHERE payload->'data'->>'reference_id' = {original.ReferenceId!.Value.ToString()}
            """).SingleAsync());
        var failedSource = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Source);
        var failedDestination = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Destination);
        Assert.Equal((20L, 0L), (failedSource.BookBalance, failedSource.HeldAmount));
        Assert.Equal((80L, 0L), (failedDestination.BookBalance, failedDestination.HeldAmount));

        fixture.Factory.Approvals.Reject.TryRemove(approval, out _);
        using var success = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
        var reversal = await success.Content.ReadFromJsonAsync<JournalEntryResponse>(Json);
        Assert.NotNull(reversal);
        using var replay = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(await success.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());

        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.Equal(1, await db.Set<IdempotencyRecord>().CountAsync(row => row.Operation == "reverse-journal" && row.Key == key));
        var source = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Source);
        var destination = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Destination);
        Assert.Equal((100L, 0L), (source.BookBalance, source.HeldAmount));
        Assert.Equal((0L, 0L), (destination.BookBalance, destination.HeldAmount));

        var originalAfter = await db.JournalEntries.AsNoTracking().Include(row => row.Lines)
            .SingleAsync(row => row.Id == seed.EntryId);
        Assert.Equal(original.PostedAt, originalAfter.PostedAt);
        Assert.Equal(original.Lines.OrderBy(row => row.LineNo).Select(row => (row.Id, row.Direction, row.Amount, row.BalanceAfter)),
            originalAfter.Lines.OrderBy(row => row.LineNo).Select(row => (row.Id, row.Direction, row.Amount, row.BalanceAfter)));
        var message = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync(row => row.AggregateId == reversal.EntryId);
        Assert.Equal("ledger.EntryPosted", message.RoutingKey);
        using var payload = JsonDocument.Parse(message.Payload);
        var envelope = payload.RootElement;
        var data = envelope.GetProperty("data");
        Assert.Equal(message.EventId, envelope.GetProperty("event_id").GetGuid());
        Assert.Equal(reversal.EntryId, envelope.GetProperty("aggregate_id").GetGuid());
        Assert.Equal("REVERSAL", data.GetProperty("entry_type").GetString());
        Assert.Equal(seed.EntryId, data.GetProperty("reverses_entry_id").GetGuid());
        Assert.Equal(original.ReferenceId, data.GetProperty("reference_id").GetGuid());
        Assert.Equal("IRR", data.GetProperty("currency").GetString());
        var lines = data.GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains(lines, line => line.GetProperty("account_id").GetGuid() == seed.Source
            && line.GetProperty("direction").GetString() == "CREDIT" && line.GetProperty("amount").GetInt64() == 80);
        Assert.Contains(lines, line => line.GetProperty("account_id").GetGuid() == seed.Destination
            && line.GetProperty("direction").GetString() == "DEBIT" && line.GetProperty("amount").GetInt64() == 80);
    }

    [Fact]
    public async Task Lost_consume_response_rolls_back_and_same_key_recovers_with_audit()
    {
        var seed = await SeedAsync();
        var approval = Guid.NewGuid().ToString();
        var key = Guid.NewGuid().ToString();
        fixture.Factory.Approvals.LoseResponseOnce[approval] = true;
        var body = Body(seed.EntryId, approval);
        using var failed = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == seed.EntryId));
            Assert.Equal(20, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Source)).BookBalance);
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
            Assert.Contains(await scope.ServiceProvider.GetRequiredService<ReversalApprovalService>().GetPendingAsync(default),
                row => row.IdempotencyKey == key);
        }
        using var success = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
        using var replay = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(await success.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        using var finalScope = fixture.Factory.Services.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await finalDb.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.Equal(100, (await finalDb.AccountBalances.SingleAsync(row => row.AccountId == seed.Source)).BookBalance);
        Assert.Equal("operator-1", await finalDb.Database.SqlQuery<string>($"""
            SELECT approved_by AS "Value" FROM reversal_approval_operations WHERE idempotency_key = {key}
            """).SingleAsync());
        Assert.DoesNotContain(await finalScope.ServiceProvider.GetRequiredService<ReversalApprovalService>().GetPendingAsync(default),
            row => row.IdempotencyKey == key);
    }

    [Fact]
    public async Task Approval_rejection_leaves_no_financial_effect_or_success_receipt()
    {
        var seed = await SeedAsync();
        var approval = Guid.NewGuid().ToString();
        var key = Guid.NewGuid().ToString();
        fixture.Factory.Approvals.Reject[approval] = true;
        using var response = await ReverseAsync(seed.EntryId, key, Body(seed.EntryId, approval));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
        Assert.Equal(20, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Source)).BookBalance);
    }

    [Fact]
    public async Task Concurrent_different_keys_cannot_use_the_same_approval()
    {
        var seed = await SeedAsync();
        var body = Body(seed.EntryId, Guid.NewGuid().ToString());
        var results = await Task.WhenAll(ReverseAsync(seed.EntryId, Guid.NewGuid().ToString(), body),
            ReverseAsync(seed.EntryId, Guid.NewGuid().ToString(), body));
        Assert.Single(results, result => result.StatusCode == HttpStatusCode.Created);
        Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict);
        foreach (var result in results) result.Dispose();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
    }

    [Fact]
    public async Task Concurrent_different_approvals_for_one_entry_commit_only_one_reversal()
    {
        var seed = await SeedAsync();
        var keys = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
        var results = await Task.WhenAll(keys.Select(key => ReverseAsync(seed.EntryId, key,
            Body(seed.EntryId, Guid.NewGuid().ToString()))));
        Assert.Single(results, result => result.StatusCode == HttpStatusCode.Created);
        var conflict = Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict);
        using (var problem = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()))
            Assert.Equal("ENTRY_ALREADY_REVERSED", problem.RootElement.GetProperty("code").GetString());
        foreach (var result in results) result.Dispose();

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reversal = await db.JournalEntries.AsNoTracking().SingleAsync(row => row.ReversesEntryId == seed.EntryId);
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(row => row.AggregateId == reversal.Id));
        Assert.Equal(1, await db.Set<IdempotencyRecord>().CountAsync(row => row.Operation == "reverse-journal" && keys.Contains(row.Key)));
        var source = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Source);
        var destination = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Destination);
        Assert.Equal((100L, 0L), (source.BookBalance, source.HeldAmount));
        Assert.Equal((0L, 0L), (destination.BookBalance, destination.HeldAmount));
    }

    [Fact]
    public async Task Failure_after_consumption_rolls_back_and_retry_completes()
    {
        var seed = await SeedAsync();
        const string key = "cstar31-late-receipt";
        var body = Body(seed.EntryId, Guid.NewGuid().ToString());
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE OR REPLACE FUNCTION cstar31_fail_receipt() RETURNS trigger AS $$
            BEGIN
                IF NEW.key = TG_ARGV[0] AND NEW.response_json IS NOT NULL THEN
                    RAISE EXCEPTION 'injected receipt failure';
                END IF;
                RETURN NEW;
            END; $$ LANGUAGE plpgsql;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER cstar31_fail_receipt_trigger BEFORE UPDATE ON idempotency_keys
            FOR EACH ROW EXECUTE FUNCTION cstar31_fail_receipt('cstar31-late-receipt');
            """);
        try
        {
            using var failed = await ReverseAsync(seed.EntryId, key, body);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == seed.EntryId));
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
            var referenceId = await db.JournalEntries.Where(row => row.Id == seed.EntryId).Select(row => row.ReferenceId).SingleAsync();
            Assert.Equal(1, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM outbox WHERE payload->'data'->>'reference_id' = {referenceId!.Value.ToString()}
                """).SingleAsync());
            var source = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Source);
            var destination = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == seed.Destination);
            Assert.Equal((20L, 0L), (source.BookBalance, source.HeldAmount));
            Assert.Equal((80L, 0L), (destination.BookBalance, destination.HeldAmount));
            Assert.Contains(await scope.ServiceProvider.GetRequiredService<ReversalApprovalService>().GetPendingAsync(default),
                row => row.IdempotencyKey == key);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER cstar31_fail_receipt_trigger ON idempotency_keys");
            await db.Database.ExecuteSqlRawAsync("DROP FUNCTION cstar31_fail_receipt()");
        }
        using var retried = await ReverseAsync(seed.EntryId, key, body);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
    }

    [Theory]
    [InlineData("S3", "ledger.reverse", HttpStatusCode.Forbidden)]
    [InlineData("S6", "ledger.read", HttpStatusCode.Forbidden)]
    [InlineData("S6", "ledger.reverse", HttpStatusCode.BadRequest)]
    public async Task Reverse_requires_s6_identity_and_reverse_scope(string clientId, string scope, HttpStatusCode expected)
    {
        var token = new string('a', 40);
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceAuth:Enabled"] = "true", ["ServiceAuth:Clients:0:ClientId"] = clientId,
                ["ServiceAuth:Clients:0:TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                ["ServiceAuth:Clients:0:Scopes:0"] = scope
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsJsonAsync($"/api/v1/journal-entries/{Guid.NewGuid()}/reverse", new { });
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Approved_reverse_records_authenticated_identity_and_full_audit_evidence()
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var approval = Guid.NewGuid().ToString();
        var correlation = Guid.NewGuid().ToString();
        var token = new string('a', 40);
        using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceAuth:Enabled"] = "true", ["ServiceAuth:Clients:0:ClientId"] = "S6",
                ["ServiceAuth:Clients:0:TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                ["ServiceAuth:Clients:0:Scopes:0"] = "ledger.reverse"
            })));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/journal-entries/{seed.EntryId}/reverse");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Correlation-ID", correlation);
        request.Content = JsonContent.Create(Body(seed.EntryId, approval), options: Json);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var reversal = await response.Content.ReadFromJsonAsync<JournalEntryResponse>(Json);
        Assert.NotNull(reversal);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        const string identity = "S6";
        const string approver = "operator-1";
        const string caseId = "case-1";
        const string amount = "80";
        const string currency = "IRR";
        var matches = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM reversal_approval_operations
            WHERE idempotency_key = {key} AND approval_id = {approval} AND entry_id = {seed.EntryId}
              AND reversal_id = {reversal.EntryId} AND initiated_by = {identity} AND correlation_id = {correlation}
              AND approved_by = {approver} AND approved_at = {DateTimeOffset.Parse("2026-12-17T15:00:00Z")}
              AND completed_at IS NOT NULL AND request_json->>'case_id' = {caseId}
              AND request_json->'amount'->>'amount' = {amount}
              AND request_json->'amount'->>'currency' = {currency}
            """).SingleAsync();
        Assert.Equal(1, matches);
    }
}
