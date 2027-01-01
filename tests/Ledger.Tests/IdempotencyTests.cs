using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.BackgroundServices;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class IdempotencyTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<HttpResponseMessage> SendAsync(string path, object body, string? key)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: Json);
        return await client.SendAsync(request);
    }

    private async Task<(Guid Source, Guid Destination)> SeedAsync()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount
        {
            Id = source, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = source, BookBalance = 100 }
        }, new LedgerAccount
        {
            Id = destination, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = destination }
        });
        await db.SaveChangesAsync();
        return (source, destination);
    }

    private static object Body(bool hold, Guid source, Guid destination, Guid reference, long amount = 30) => hold
        ? new CreateHoldRequest(source, new MoneyDto(amount, "IRR"), reference, 900, "idempotency test")
        : new PostJournalEntryRequest("ADJUSTMENT", "MANUAL", reference, "idempotency test", "IRR",
            new[] { new PostJournalLineRequest(source, "DEBIT", amount),
                new PostJournalLineRequest(destination, "CREDIT", amount) });

    [Fact]
    public async Task Expired_response_is_pruned_but_key_cannot_execute_again()
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var reference = Guid.NewGuid();
        var body = Body(true, seed.Source, seed.Destination, reference);
        using var first = await SendAsync("/api/v1/holds", body, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var freshKey = Guid.NewGuid().ToString();
        using var fresh = await SendAsync("/api/v1/holds", Body(true, seed.Source, seed.Destination, Guid.NewGuid(), 10), freshKey);
        Assert.Equal(HttpStatusCode.Created, fresh.StatusCode);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Set<IdempotencyRecord>().Where(row => row.Key == key)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RetainUntil, DateTimeOffset.UtcNow.AddMinutes(-1)));
            await IdempotencyRetentionWorker.PruneBatchAsync(db, CancellationToken.None);
            var receipt = await db.Set<IdempotencyRecord>().AsNoTracking().SingleAsync(row => row.Key == key);
            Assert.Null(receipt.ResponseJson);
            Assert.NotNull((await db.Set<IdempotencyRecord>().AsNoTracking().SingleAsync(row => row.Key == freshKey)).ResponseJson);
        }
        using var retry = await SendAsync("/api/v1/holds", body, key);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal("IDEMPOTENCY_RESPONSE_EXPIRED", (await retry.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("code").GetString());
        using var different = await SendAsync("/api/v1/holds", Body(true, seed.Source, seed.Destination, reference, 40), key);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await different.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("code").GetString());
        using var client = fixture.Factory.CreateClient();
        using var inquiry = await client.GetAsync($"/api/v1/operations?operation=HOLD&idempotency_key={key}");
        Assert.Equal(HttpStatusCode.Conflict, inquiry.StatusCode);
        using var verify = fixture.Factory.Services.CreateScope();
        var context = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await context.Holds.CountAsync(row => row.ReferenceId == reference));
        Assert.Equal(40, (await context.AccountBalances.FindAsync(seed.Source))!.HeldAmount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_request_replay_and_changed_body_have_one_business_effect(bool hold)
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var reference = Guid.NewGuid();
        var path = hold ? "/api/v1/holds" : "/api/v1/entries";
        var body = Body(hold, seed.Source, seed.Destination, reference);
        using var first = await SendAsync(path, body, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var replay = await SendAsync(hold ? path : "/api/v1/journal-entries", body, key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        using var conflict = await SendAsync(path, Body(hold, seed.Source, seed.Destination, reference, 40), key);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("application/problem+json", conflict.Content.Headers.ContentType!.MediaType);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await conflict.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("code").GetString());
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, hold ? await db.Holds.CountAsync(row => row.ReferenceId == reference)
            : await db.JournalEntries.CountAsync(row => row.ReferenceId == reference));
        if (!hold)
        {
            var entryId = await db.JournalEntries.Where(row => row.ReferenceId == reference)
                .Select(row => row.Id).SingleAsync();
            Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(row => row.AggregateId == entryId));
        }
        var balance = (await db.AccountBalances.FindAsync(seed.Source))!;
        Assert.Equal(hold ? 100L : 70L, balance.BookBalance);
        Assert.Equal(hold ? 30L : 0L, balance.HeldAmount);
        var record = await db.Set<IdempotencyRecord>().SingleAsync(row => row.Key == key);
        Assert.True(record.RetainUntil - record.CreatedAt >= TimeSpan.FromHours(24));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_identical_requests_commit_one_effect(bool hold)
    {
        var seed = await SeedAsync();
        var reference = Guid.NewGuid();
        var key = Guid.NewGuid().ToString();
        var body = Body(hold, seed.Source, seed.Destination, reference);
        var path = hold ? "/api/v1/holds" : "/api/v1/entries";
        var responses = await Task.WhenAll(SendAsync(path, body, key), SendAsync(path, body, key));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            Assert.Equal(await responses[0].Content.ReadAsStringAsync(), await responses[1].Content.ReadAsStringAsync());
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, hold ? await db.Holds.CountAsync(row => row.ReferenceId == reference)
                : await db.JournalEntries.CountAsync(row => row.ReferenceId == reference));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_business_operation_rolls_back_the_key_and_can_be_retried(bool hold)
    {
        var seed = await SeedAsync();
        var key = Guid.NewGuid().ToString();
        var reference = Guid.NewGuid();
        var path = hold ? "/api/v1/holds" : "/api/v1/entries";
        using var failure = await SendAsync(path, Body(hold, seed.Source, seed.Destination, reference, 200), key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failure.StatusCode);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
            Assert.Equal(100L, (await db.AccountBalances.FindAsync(seed.Source))!.BookBalance);
            Assert.Equal(0L, (await db.AccountBalances.FindAsync(seed.Source))!.HeldAmount);
        }
        using var retry = await SendAsync(path, Body(hold, seed.Source, seed.Destination, reference), key);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_key_is_rejected(bool hold)
    {
        var seed = await SeedAsync();
        using var response = await SendAsync(hold ? "/api/v1/holds" : "/api/v1/entries",
            Body(hold, seed.Source, seed.Destination, Guid.NewGuid()), null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/entries")]
    [InlineData("/api/v1/journal-entries")]
    public async Task Unbalanced_direct_posting_has_no_financial_or_idempotency_effect(string path)
    {
        var seed = await SeedAsync();
        var reference = Guid.NewGuid();
        var key = Guid.NewGuid().ToString();
        int outboxCount;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            outboxCount = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                .Set<OutboxMessage>().CountAsync();
        }
        var body = new PostJournalEntryRequest("ADJUSTMENT", "MANUAL", reference,
            "unbalanced request", "IRR", new[]
            {
                new PostJournalLineRequest(seed.Source, "DEBIT", 30),
                new PostJournalLineRequest(seed.Destination, "CREDIT", 20)
            });
        using var failure = await SendAsync(path, body, key);
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.Equal("UNBALANCED_ENTRY", (await failure.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("code").GetString());
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.JournalEntries.AnyAsync(entry => entry.ReferenceId == reference));
            Assert.False(await db.JournalLines.AnyAsync(line => line.AccountId == seed.Source
                || line.AccountId == seed.Destination));
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(record => record.Key == key));
            Assert.Equal(outboxCount, await db.Set<OutboxMessage>().CountAsync());
            Assert.Equal(100L, (await db.AccountBalances.FindAsync(seed.Source))!.BookBalance);
            Assert.Equal(0L, (await db.AccountBalances.FindAsync(seed.Destination))!.BookBalance);
        }
        using var retry = await SendAsync(path, Body(false, seed.Source, seed.Destination, reference), key);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var posted = (await retry.Content.ReadFromJsonAsync<JournalEntryResponse>(Json))!;
        using var client = fixture.Factory.CreateClient();
        var read = (await client.GetFromJsonAsync<JournalEntryResponse>(
            $"/api/v1/journal-entries/{posted.EntryId}", Json))!;
        Assert.Equal(posted.EntryId, read.EntryId);
        Assert.Equal(posted.EntryNumber, read.EntryNumber);
        Assert.Equal(posted.Lines, read.Lines);
    }
}
