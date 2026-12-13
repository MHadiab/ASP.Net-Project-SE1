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

// جلسهٔ ۱۰ — تست‌های هم‌زمانی S2.
// شش شرط تمرین: PostgreSQL واقعی (Testcontainers)، بدون تراکنش دور تست (هر درخواست HTTP تراکنش خودش را
// Commit می‌کند)، شروع هم‌زمان با مانع، Pool کافی (پیش‌فرض Npgsql برابر ۱۰۰ است)، بررسی مستقیم دیتابیس، تکرار.
// تعداد تکرار: پیش‌فرض ۱۰ (CI)؛ روی لپ‌تاپ:  RACE_ITERATIONS=20 dotnet test --filter "FullyQualifiedName~ConcurrencyTests"
public class ConcurrencyTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    static ConcurrencyTests() => ThreadPool.SetMinThreads(64, 64);

    public static IEnumerable<object[]> Rounds()
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("RACE_ITERATIONS"), out var value) && value > 0
            ? value : 10;
        return Enumerable.Range(1, count).Select(round => new object[] { round });
    }

    private sealed record Reply(string Kind, HttpStatusCode Status, string Body)
    {
        public string? Code => Status >= HttpStatusCode.BadRequest
            ? JsonDocument.Parse(Body).RootElement.GetProperty("code").GetString() : null;
    }

    // همهٔ کارها پشت یک مانع منتظر می‌مانند و با هم رها می‌شوند.
    private static async Task<T[]> RunTogetherAsync<T>(IReadOnlyList<Func<Task<T>>> jobs)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;
        var tasks = jobs.Select(job => Task.Run(async () =>
        {
            Interlocked.Increment(ref ready);
            await gate.Task;
            return await job();
        })).ToArray();
        while (Volatile.Read(ref ready) < jobs.Count) await Task.Delay(5);
        gate.SetResult();
        return await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private async Task<Reply> PostAsync(string kind, string path, string key, object body)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: Json);
        using var response = await client.SendAsync(request);
        return new Reply(kind, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<Guid> SeedAccountAsync(long bookBalance)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount
        {
            Id = id, AccountType = AccountType.CUSTOMER, PostingAllowed = true,
            Balance = new AccountBalance { AccountId = id, BookBalance = bookBalance }
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static Task<long> TotalBookAsync(AppDbContext db) =>
        db.AccountBalances.AsNoTracking().SumAsync(balance => balance.BookBalance);

    // ── S2.1  FR-LDG-02 / NFR-LDG-02 / BR-LDG-04: ۲۰ Hold هم‌زمان نباید بیش از موجودی بلوکه کند ──
    [Theory]
    [MemberData(nameof(Rounds))]
    public async Task Twenty_concurrent_holds_never_reserve_more_than_the_balance(int round)
    {
        var account = await SeedAccountAsync(1_000_000);

        var replies = await RunTogetherAsync(Enumerable.Range(0, 20)
            .Select<int, Func<Task<Reply>>>(_ => () => PostAsync("hold", "/api/v1/holds", Guid.NewGuid().ToString(),
                new CreateHoldRequest(account, new MoneyDto(100_000, "IRR"), Guid.NewGuid(), 600, null)))
            .ToList());

        Assert.DoesNotContain(replies, reply => (int)reply.Status >= 500);
        Assert.Equal(10, replies.Count(reply => reply.Status == HttpStatusCode.Created));
        Assert.Equal(10, replies.Count(reply =>
            reply.Status == HttpStatusCode.UnprocessableEntity && reply.Code == "INSUFFICIENT_FUNDS"));

        // بررسی مستقیم دیتابیس، نه فقط پاسخ‌ها.
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balance = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == account);
        Assert.Equal(1_000_000, balance.BookBalance);
        Assert.Equal(1_000_000, balance.HeldAmount);
        Assert.Equal(0, balance.BookBalance - balance.HeldAmount);
        var active = db.Holds.AsNoTracking().Where(hold => hold.AccountId == account && hold.Status == HoldStatus.Active);
        Assert.Equal(10, await active.CountAsync());
        Assert.Equal(balance.HeldAmount, await active.SumAsync(hold => hold.Amount));
    }

    // ── S2.2  FR-LDG-04 / BR-LDG-06: ۱۰ Capture و ۱۰ Release هم‌زمان روی یک Hold ──
    // در این طراحی Release تکراریِ یک Hold آزادشده «idempotent» است و ۲۰۰ می‌گیرد (Concurrent_releases_free_funds_once)،
    // پس به‌جای «دقیقاً یکی از ۲۰ موفق»، نتیجهٔ درست دو حالت قطعی دارد؛ برنده هر که باشد، فقط یکی از این دو حالت رخ می‌دهد.
    [Theory]
    [MemberData(nameof(Rounds))]
    public async Task Capture_and_release_racing_on_one_hold_settle_exactly_once(int round)
    {
        var source = await SeedAccountAsync(1_000_000);
        var destination = await SeedAccountAsync(0);
        var created = await PostAsync("setup", "/api/v1/holds", Guid.NewGuid().ToString(),
            new CreateHoldRequest(source, new MoneyDto(500_000, "IRR"), Guid.NewGuid(), 600, null));
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var holdId = JsonSerializer.Deserialize<HoldResponse>(created.Body, Json)!.HoldId;

        long totalBefore;
        using (var scope = fixture.Factory.Services.CreateScope())
            totalBefore = await TotalBookAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>());

        var jobs = new List<Func<Task<Reply>>>();
        for (var i = 0; i < 10; i++)
        {
            jobs.Add(() => PostAsync("capture", $"/api/v1/holds/{holdId}/capture", Guid.NewGuid().ToString(),
                new CaptureHoldRequest("INTERNAL", destination, null)));
            jobs.Add(() => PostAsync("release", $"/api/v1/holds/{holdId}/release", Guid.NewGuid().ToString(),
                new ReleaseHoldRequest("race")));
        }
        var replies = await RunTogetherAsync(jobs);

        Assert.DoesNotContain(replies, reply => (int)reply.Status >= 500);
        var captures = replies.Where(reply => reply.Kind == "capture").ToArray();
        var releases = replies.Where(reply => reply.Kind == "release").ToArray();

        using var verify = fixture.Factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        var hold = await db.Holds.AsNoTracking().SingleAsync(row => row.Id == holdId);
        var sourceBalance = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == source);
        var destinationBalance = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == destination);
        var journals = await db.JournalEntries.AsNoTracking().CountAsync(entry => entry.HoldId == holdId);

        Assert.Equal(0, sourceBalance.HeldAmount);                       // رزرو هیچ‌وقت دوبار آزاد نمی‌شود
        Assert.Equal(totalBefore, await TotalBookAsync(db));             // جمع موجودی‌ها ثابت می‌ماند

        if (hold.Status == HoldStatus.Captured)
        {
            Assert.Single(captures, reply => reply.Status == HttpStatusCode.OK);
            Assert.Equal(9, captures.Count(reply => reply.Status == HttpStatusCode.Conflict));
            Assert.All(releases, reply => Assert.Equal(HttpStatusCode.Conflict, reply.Status));
            Assert.Equal(1, journals);                                   // دقیقاً یک سند انتقال
            Assert.Equal(500_000, sourceBalance.BookBalance);
            Assert.Equal(500_000, destinationBalance.BookBalance);
        }
        else
        {
            Assert.Equal(HoldStatus.Released, hold.Status);
            Assert.All(captures, reply => Assert.Equal(HttpStatusCode.Conflict, reply.Status));
            Assert.All(releases, reply => Assert.Equal(HttpStatusCode.OK, reply.Status));
            Assert.Equal(0, journals);                                   // هیچ سندی
            Assert.Equal(1_000_000, sourceBalance.BookBalance);
            Assert.Equal(0, destinationBalance.BookBalance);
        }
    }

    // ── Key-Idempotency هم‌زمان روی POST /api/v1/holds: ۱۰ درخواست، یک کلید، یک بدنه ──
    [Theory]
    [MemberData(nameof(Rounds))]
    public async Task Ten_concurrent_hold_requests_with_one_key_create_one_hold(int round)
    {
        var account = await SeedAccountAsync(1_000_000);
        var transfer = Guid.NewGuid();
        var key = Guid.NewGuid().ToString();
        var body = new CreateHoldRequest(account, new MoneyDto(100_000, "IRR"), transfer, 600, null);

        var replies = await RunTogetherAsync(Enumerable.Range(0, 10)
            .Select<int, Func<Task<Reply>>>(_ => () => PostAsync("hold", "/api/v1/holds", key, body)).ToList());

        Assert.DoesNotContain(replies, reply => (int)reply.Status >= 500);
        Assert.All(replies, reply => Assert.Contains(reply.Status, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }));
        var successes = replies.Where(reply => reply.Status == HttpStatusCode.Created).ToArray();
        Assert.NotEmpty(successes);
        Assert.Single(successes.Select(reply => reply.Body).Distinct());  // همه همان پاسخ اول؛ شناسهٔ دومی نیست

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Holds.AsNoTracking().CountAsync(hold => hold.ReferenceId == transfer));
        Assert.Equal(100_000, (await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == account)).HeldAmount);
    }
}
