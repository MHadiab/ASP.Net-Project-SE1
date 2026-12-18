using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class ReverseEndpointTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<(Guid EntryId, Guid Source, Guid Destination)> SeedAsync()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        db.LedgerAccounts.AddRange(
            new LedgerAccount
            {
                Id = source, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = source, BookBalance = 100 }
            },
            new LedgerAccount
            {
                Id = destination, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = destination }
            });
        await db.SaveChangesAsync();
        var entry = await new PostingService(db).PostAsync(new JournalEntry
        {
            EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER",
            ReferenceId = Guid.NewGuid(), Description = "Reverse endpoint test",
            CorrelationId = "reverse-endpoint-tests", CreatedBy = "Ledger.Tests",
            Lines =
            [
                new JournalLine { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 80 },
                new JournalLine { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 80 }
            ]
        });
        return (entry.Id, source, destination);
    }

    private async Task<HttpResponseMessage> ReverseAsync(string entryId, string? key, ReverseEntryRequest body)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/journal-entries/{entryId}/reverse");
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: Json);
        return await client.SendAsync(request);
    }

    private static ReverseEntryRequest Body(Guid entryId, string approval) =>
        new("Settlement rejected", "case-endpoint", approval, entryId, new MoneyDto(80, "IRR"));

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("code").GetString()!;
    }

    private async Task AssertOriginalBalancesAsync(Guid entryId, Guid source, Guid destination)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == entryId));
        Assert.Equal(20, (await db.AccountBalances.SingleAsync(row => row.AccountId == source)).BookBalance);
        Assert.Equal(80, (await db.AccountBalances.SingleAsync(row => row.AccountId == destination)).BookBalance);
    }

    [Fact]
    public async Task Committed_reversal_replays_and_is_recoverable_by_operation_key()
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var body = Body(seed.EntryId, Guid.NewGuid().ToString());

        using var created = await ReverseAsync(seed.EntryId.ToString(), key, body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var reversal = await created.Content.ReadFromJsonAsync<JournalEntryResponse>(Json);
        Assert.NotNull(reversal);
        Assert.Equal(seed.EntryId, reversal.ReversesEntryId);
        Assert.Equal(body.CaseId, reversal.CaseId);
        Assert.Equal(body.Reason, reversal.ReversalReason);
        Assert.Equal(2, reversal.Lines.Count);

        using var replay = await ReverseAsync(seed.EntryId.ToString(), key, body);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(await created.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());

        using var changed = await ReverseAsync(seed.EntryId.ToString(), key, body with { Reason = "Changed body" });
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", await ErrorCodeAsync(changed));

        using var client = fixture.Factory.CreateClient();
        using var inquiry = await client.GetAsync($"/api/v1/operations?operation=REVERSE&idempotency_key={Uri.EscapeDataString(key)}");
        Assert.Equal(HttpStatusCode.OK, inquiry.StatusCode);
        var recovered = await inquiry.Content.ReadFromJsonAsync<OperationInquiryResponse>(Json);
        Assert.NotNull(recovered);
        Assert.Equal("COMMITTED", recovered.Status);
        Assert.Equal(201, recovered.HttpStatus);
        Assert.Equal(reversal.EntryId, recovered.Response.Deserialize<JournalEntryResponse>(Json)!.EntryId);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.Equal(100, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Source)).BookBalance);
        Assert.Equal(0, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Destination)).BookBalance);
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("body-entry")]
    [InlineData("missing-resource")]
    [InlineData("blank-reason")]
    public async Task Reusing_a_committed_key_with_changed_request_returns_conflict(string scenario)
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var body = Body(seed.EntryId, Guid.NewGuid().ToString());
        using var created = await ReverseAsync(seed.EntryId.ToString(), key, body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var entryId = seed.EntryId;
        switch (scenario)
        {
            case "amount": body = body with { Amount = new MoneyDto(79, "IRR") }; break;
            case "currency": body = body with { Amount = new MoneyDto(80, "USD") }; break;
            case "body-entry": body = body with { EntryId = Guid.NewGuid() }; break;
            case "missing-resource": entryId = Guid.NewGuid(); body = body with { EntryId = entryId }; break;
            case "blank-reason": body = body with { Reason = " " }; break;
        }

        using var response = await ReverseAsync(entryId.ToString(), key, body);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", await ErrorCodeAsync(response));
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.Equal(100, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Source)).BookBalance);
        Assert.Equal(0, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Destination)).BookBalance);
    }

    [Fact]
    public async Task Reusing_a_pending_key_with_changed_amount_returns_conflict_and_original_can_retry()
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var approval = Guid.NewGuid().ToString();
        var body = Body(seed.EntryId, approval);
        fixture.Factory.Approvals.LoseResponseOnce[approval] = true;

        using var failed = await ReverseAsync(seed.EntryId.ToString(), key, body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using var changed = await ReverseAsync(seed.EntryId.ToString(), key,
            body with { Amount = new MoneyDto(79, "IRR") });
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", await ErrorCodeAsync(changed));
        await AssertOriginalBalancesAsync(seed.EntryId, seed.Source, seed.Destination);

        using var retried = await ReverseAsync(seed.EntryId.ToString(), key, body);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
    }

    [Theory]
    [InlineData("invalid-entry-id")]
    [InlineData("empty-entry-id")]
    [InlineData("missing-key")]
    [InlineData("blank-reason")]
    [InlineData("mismatched-entry")]
    [InlineData("wrong-amount")]
    [InlineData("missing-case")]
    [InlineData("missing-approval")]
    public async Task Invalid_requests_return_400_without_financial_effect_or_receipt(string scenario)
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var body = Body(seed.EntryId, Guid.NewGuid().ToString());
        var pathEntryId = seed.EntryId.ToString();
        string? requestKey = key;
        switch (scenario)
        {
            case "invalid-entry-id": pathEntryId = "not-a-uuid"; break;
            case "empty-entry-id": pathEntryId = Guid.Empty.ToString(); break;
            case "missing-key": requestKey = null; break;
            case "blank-reason": body = body with { Reason = " " }; break;
            case "mismatched-entry": body = body with { EntryId = Guid.NewGuid() }; break;
            case "wrong-amount": body = body with { Amount = new MoneyDto(79, "IRR") }; break;
            case "missing-case": body = body with { CaseId = null }; break;
            case "missing-approval": body = body with { ApprovalId = null }; break;
        }

        using var response = await ReverseAsync(pathEntryId, requestKey, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ERROR_VALIDATION", await ErrorCodeAsync(response));
        await AssertOriginalBalancesAsync(seed.EntryId, seed.Source, seed.Destination);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM reversal_approval_operations WHERE idempotency_key = {key}
            """).SingleAsync());
    }

    [Fact]
    public async Task Missing_original_returns_404_without_an_approval_operation()
    {
        var entryId = Guid.NewGuid();
        var key = Guid.NewGuid().ToString();
        using var response = await ReverseAsync(entryId.ToString(), key, Body(entryId, Guid.NewGuid().ToString()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("NOT_FOUND", await ErrorCodeAsync(response));
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM reversal_approval_operations WHERE idempotency_key = {key}
            """).SingleAsync());
    }

    [Fact]
    public async Task Duplicate_and_reversal_of_reversal_return_defined_409_errors()
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        using var created = await ReverseAsync(seed.EntryId.ToString(), key,
            Body(seed.EntryId, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var reversal = await created.Content.ReadFromJsonAsync<JournalEntryResponse>(Json);
        Assert.NotNull(reversal);

        using var duplicate = await ReverseAsync(seed.EntryId.ToString(), Guid.NewGuid().ToString(),
            Body(seed.EntryId, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("ENTRY_ALREADY_REVERSED", await ErrorCodeAsync(duplicate));

        using var reversalOfReversal = await ReverseAsync(reversal.EntryId.ToString(), Guid.NewGuid().ToString(),
            Body(reversal.EntryId, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, reversalOfReversal.StatusCode);
        Assert.Equal("ENTRY_NOT_REVERSIBLE", await ErrorCodeAsync(reversalOfReversal));

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReversesEntryId == seed.EntryId));
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == reversal.EntryId));
        Assert.Equal(100, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Source)).BookBalance);
        Assert.Equal(0, (await db.AccountBalances.SingleAsync(row => row.AccountId == seed.Destination)).BookBalance);
    }
}
