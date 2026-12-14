using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class ReleaseHoldTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<HttpResponseMessage> PostAsync(string path, object body, string? key)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: Json);
        return await client.SendAsync(request);
    }

    private Task<HttpResponseMessage> ReleaseAsync(Guid holdId, string? key, string? reason = "test") =>
        PostAsync($"/api/v1/holds/{holdId}/release", new ReleaseHoldRequest(reason), key);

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

    private async Task<Guid> CreateHoldAsync(Guid account, long amount)
    {
        using var response = await PostAsync("/api/v1/holds",
            new CreateHoldRequest(account, new MoneyDto(amount, "IRR"), Guid.NewGuid(), 900, null),
            Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hold_id").GetGuid();
    }

    // وضعیت واقعی دیتابیس (نه پاسخ API)
    private async Task<(long Book, long Held, HoldStatus Status)> ReadAsync(Guid account, Guid hold)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balance = await db.AccountBalances.AsNoTracking().SingleAsync(b => b.AccountId == account);
        var status = (await db.Holds.AsNoTracking().SingleAsync(h => h.Id == hold)).Status;
        return (balance.BookBalance, balance.HeldAmount, status);
    }

    private static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;

    [Fact]
    public async Task Release_frees_funds_marks_hold_released_and_posts_no_entry()
    {
        var (source, _) = await SeedAsync();
        var hold = await CreateHoldAsync(source, 30);

        using var response = await ReleaseAsync(hold, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("RELEASED", (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("status").GetString());
        var state = await ReadAsync(source, hold);
        Assert.Equal((100L, 0L, HoldStatus.Released), state);   // وضعیت باید توی DB هم Released باشه
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.JournalEntries.AnyAsync(e => e.HoldId == hold));
    }

    [Fact]
    public async Task Same_key_and_body_replays_the_response_and_frees_funds_once()
    {
        var (source, _) = await SeedAsync();
        var target = await CreateHoldAsync(source, 30);
        await CreateHoldAsync(source, 20);                       // این Hold نباید دست بخوره
        var key = Guid.NewGuid().ToString();

        using var first = await ReleaseAsync(target, key);
        using var replay = await ReleaseAsync(target, key);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(20L, (await ReadAsync(source, target)).Held);
    }

    [Fact]
    public async Task Same_key_for_another_hold_is_rejected()
    {
        var (source, _) = await SeedAsync();
        var a = await CreateHoldAsync(source, 30);
        var b = await CreateHoldAsync(source, 20);
        var key = Guid.NewGuid().ToString();

        using var first = await ReleaseAsync(a, key);
        using var conflict = await ReleaseAsync(b, key);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", await CodeAsync(conflict));
        var stateB = await ReadAsync(source, b);
        Assert.Equal(HoldStatus.Active, stateB.Status);
        Assert.Equal(20L, stateB.Held);
    }

    [Fact]
    public async Task Releasing_again_with_a_new_key_does_not_free_funds_twice()
    {
        var (source, _) = await SeedAsync();
        var a = await CreateHoldAsync(source, 30);
        await CreateHoldAsync(source, 20);

        using var first = await ReleaseAsync(a, Guid.NewGuid().ToString());
        using var second = await ReleaseAsync(a, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(20L, (await ReadAsync(source, a)).Held);
    }

    [Fact]
    public async Task Concurrent_releases_free_funds_once()
    {
        var (source, _) = await SeedAsync();
        var a = await CreateHoldAsync(source, 30);
        await CreateHoldAsync(source, 20);

        var responses = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => ReleaseAsync(a, Guid.NewGuid().ToString())));
        try
        {
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            var state = await ReadAsync(source, a);
            Assert.Equal(20L, state.Held);
            Assert.Equal(HoldStatus.Released, state.Status);
        }
        finally { foreach (var r in responses) r.Dispose(); }
    }

    [Fact]
    public async Task Captured_hold_cannot_be_released()
    {
        var (source, destination) = await SeedAsync();
        var hold = await CreateHoldAsync(source, 30);
        using var capture = await PostAsync($"/api/v1/holds/{hold}/capture",
            new CaptureHoldRequest("INTERNAL", destination, null), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, capture.StatusCode);

        using var response = await ReleaseAsync(hold, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("HOLD_ALREADY_CAPTURED", await CodeAsync(response));
        Assert.Equal((70L, 0L, HoldStatus.Captured), await ReadAsync(source, hold));
    }

    [Fact]
    public async Task Unknown_hold_returns_404()
    {
        using var response = await ReleaseAsync(Guid.NewGuid(), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("HOLD_NOT_FOUND", await CodeAsync(response));
    }

    [Fact]
    public async Task Missing_key_is_rejected()
    {
        var (source, _) = await SeedAsync();
        var hold = await CreateHoldAsync(source, 30);

        using var response = await ReleaseAsync(hold, key: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ERROR_VALIDATION", await CodeAsync(response));
        Assert.Equal(HoldStatus.Active, (await ReadAsync(source, hold)).Status);
    }

    [Fact]
    public async Task Too_long_reason_is_rejected()
    {
        var (source, _) = await SeedAsync();
        var hold = await CreateHoldAsync(source, 30);

        using var response = await ReleaseAsync(hold, Guid.NewGuid().ToString(), new string('x', 201));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ERROR_VALIDATION", await CodeAsync(response));
    }
}