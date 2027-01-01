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

public class Cstar12StatusTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<Guid> Seed(long amount = 0)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount
        {
            Id = id, AccountType = AccountType.CUSTOMER, PostingAllowed = true,
            Balance = new AccountBalance { AccountId = id, BookBalance = amount }
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<LedgerAccount> Read(Guid id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .LedgerAccounts.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    private static async Task Notify(HttpClient client, Guid id, bool active)
    {
        using var result = await client.PatchAsJsonAsync($"/api/v1/accounts/{id}/status", new { active });
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
    }

    [Fact]
    public async Task Status_changes_preserve_reason_and_create_one_atomic_audit_per_change()
    {
        using var client = fixture.Factory.CreateClient();
        var id = await Seed();
        using var put = await client.PutAsJsonAsync($"/api/v1/ledger-accounts/{id}/permission",
            new { allowed = false, reason = "review" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        await Notify(client, id, true);
        await Notify(client, id, true);
        Assert.Equal("review", (await Read(id)).Reason);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var audit = await db.Set<AccountPermissionAudit>().AsNoTracking()
            .Where(row => row.AccountId == id).OrderBy(row => row.OccurredAt).ToListAsync();
        Assert.Equal(2, audit.Count);
        Assert.Equal((true, false, (string?)null, "review", "permission"),
            (audit[0].OldAllowed, audit[0].NewAllowed, audit[0].OldReason, audit[0].NewReason, audit[0].Source));
        Assert.Equal((false, true, "review", "review", "s1-status"),
            (audit[1].OldAllowed, audit[1].NewAllowed, audit[1].OldReason, audit[1].NewReason, audit[1].Source));
        Assert.All(audit, row => Assert.False(string.IsNullOrWhiteSpace(row.CorrelationId)));
    }

    [Fact]
    public async Task Audit_insert_failure_rolls_back_permission_change()
    {
        using var client = fixture.Factory.CreateClient();
        var id = await Seed();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE account_permission_audit ADD CONSTRAINT reject_audit CHECK (false) NOT VALID");
        try
        {
            using var response = await client.PatchAsJsonAsync($"/api/v1/accounts/{id}/status", new { active = false });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.True((await Read(id)).PostingAllowed);
            Assert.False(await db.Set<AccountPermissionAudit>().AnyAsync(row => row.AccountId == id));
        }
        finally { await db.Database.ExecuteSqlRawAsync("ALTER TABLE account_permission_audit DROP CONSTRAINT reject_audit"); }
    }

    [Fact]
    public async Task Duplicate_status_preserves_explicit_reason_timestamp_and_row_version()
    {
        using var client = fixture.Factory.CreateClient();
        var id = await Seed();
        await Notify(client, id, false);
        foreach (var reason in new[] { "review", "extended review" })
        {
            using var put = await client.PutAsJsonAsync($"/api/v1/ledger-accounts/{id}/permission",
                new { allowed = false, reason });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal(reason, (await Read(id)).Reason);
        }
        var before = await Read(id);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Notify(client, id, false)));
        var after = await Read(id);
        Assert.False(after.PostingAllowed);
        Assert.Equal(before.Reason, after.Reason);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.Xmin, after.Xmin);
        await Notify(client, id, true);
        var open = await Read(id);
        Assert.True(open.PostingAllowed);
        await Notify(client, id, true);
        Assert.Equal(open.Xmin, (await Read(id)).Xmin);
    }

    [Fact]
    public async Task Freeze_blocks_new_hold_and_capture_but_not_balance_or_release()
    {
        using var client = fixture.Factory.CreateClient();
        var id = await Seed(100);
        var target = await Seed();
        async Task<HttpResponseMessage> Post(string suffix, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/holds" + suffix);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            request.Content = JsonContent.Create(body, options: Json);
            return await client.SendAsync(request);
        }
        async Task Balance(long held)
        {
            var b = await client.GetFromJsonAsync<BalanceResponse>($"/api/v1/ledger-accounts/{id}/balance", Json);
            Assert.NotNull(b);
            Assert.Equal(100, b.Book.Amount);
            Assert.Equal(held, b.Held.Amount);
            Assert.Equal(100 - held, b.Available.Amount);
        }
        static async Task Blocked(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ACCOUNT_BLOCKED", problem.GetProperty("code").GetString());
        }
        CreateHoldRequest NewHold() => new(id, new MoneyDto(30, "IRR"), Guid.NewGuid(), 600, null);
        using var created = await Post("", NewHold());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var hold = await created.Content.ReadFromJsonAsync<HoldResponse>(Json);
        Assert.NotNull(hold);
        await Notify(client, id, false);
        using var denied = await Post("", NewHold());
        await Blocked(denied);
        using var capture = await Post($"/{hold.HoldId}/capture", new CaptureHoldRequest("INTERNAL", target, null));
        await Blocked(capture);
        await Balance(30);
        using var release = await Post($"/{hold.HoldId}/release", new ReleaseHoldRequest("cancel"));
        Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        await Balance(0);
        await Notify(client, id, true);
        using var retry = await Post("", NewHold());
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        await Balance(30);
    }
}
