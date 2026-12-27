using System.Net;
using System.Text;
using System.Text.Json;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Ledger.Tests;

// Session 12 attack tests for S2. Each test sends a hostile request to a real host (WebApplicationFactory + PostgreSQL)
// with service authentication ON, then checks the status code AND that nothing changed in the database.
// Keys are created inside the test run (see SecuredLedgerFactory); no real key or env file is used.
public sealed class AttackFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("postgres:17").Build();
    public SecuredLedgerFactory Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _database.StartAsync();
        Factory = new SecuredLedgerFactory(_database.GetConnectionString());
        using var scope = Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _database.DisposeAsync();
    }
}

[Trait("Category", "Attack")]
public class SecurityAttackTests(AttackFixture fixture) : IClassFixture<AttackFixture>
{
    private SecuredLedgerFactory Factory => fixture.Factory;

    private static readonly Guid SomeAccount = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SomeTransfer = Guid.Parse("22222222-2222-4222-8222-222222222222");

    // One representative endpoint for each of the five policies (ledger.accounts, holds, read, post, reverse).
    public static TheoryData<string, string, string> PolicyEndpoints => new()
    {
        { "ledger.accounts", "POST", "/api/v1/ledger-accounts" },
        { "ledger.holds", "POST", "/api/v1/holds" },
        { "ledger.read", "GET", $"/api/v1/ledger-accounts/{SomeAccount}/balance" },
        { "ledger.post", "POST", "/api/v1/entries" },
        { "ledger.reverse", "POST", $"/api/v1/journal-entries/{SomeAccount}/reverse" },
    };

    // ---------- helpers ----------

    private static HttpRequestMessage Request(string method, string path, string? body = "{}", string? bearer = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is not ("GET" or "OPTIONS") && body is not null)
        {
            // Content-Length is set explicitly so the size-limit middleware sees it in the in-memory test server too.
            var bytes = Encoding.UTF8.GetBytes(body);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new("application/json");
            request.Content.Headers.ContentLength = bytes.Length;
        }
        if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
        return request;
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request)
    {
        using var client = Factory.CreateClient();
        return await client.SendAsync(request);
    }

    private static string RandomToken() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static string HoldBody(string amountJson, string currency = "IRR") =>
        $$"""{"account_id":"{{SomeAccount}}","amount":{"amount":{{amountJson}},"currency":"{{currency}}"},"transfer_id":"{{SomeTransfer}}"}""";

    private async Task<(int Holds, int Accounts, int Entries)> Counts()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.Holds.CountAsync(), await db.LedgerAccounts.CountAsync(), await db.JournalEntries.CountAsync());
    }

    private static async Task<JsonDocument> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private SecuredLedgerFactory.TestKey Key(string name) => name switch
    {
        "s3" => Factory.S3Holds,
        "s1" => Factory.S1Accounts,
        "s4" => Factory.S4ReadOnly,
        "s6" => Factory.S6Reverse,
        "poster" => Factory.Poster,
        "reverse-not-s6" => Factory.ReverseNotS6,
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    // ---------- 1. identity: no key, unknown key, malformed key, expired key ----------

    [Theory]
    [MemberData(nameof(PolicyEndpoints))]
    public async Task No_key_is_401_for_every_policy(string policy, string method, string path)
    {
        var before = await Counts();

        var response = await Send(Request(method, path));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.Equal(before, await Counts());
        Assert.False(string.IsNullOrEmpty(policy));
    }

    [Theory]
    [MemberData(nameof(PolicyEndpoints))]
    public async Task Unknown_key_is_401_for_every_policy(string policy, string method, string path)
    {
        var before = await Counts();

        var response = await Send(Request(method, path, bearer: RandomToken()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await Counts());
        Assert.False(string.IsNullOrEmpty(policy));
    }

    [Theory]
    [InlineData("Basic dXNlcjpwYXNzd29yZC1wYXNzd29yZC1wYXNzd29yZA==")] // wrong scheme
    [InlineData("Bearer short")]                                       // shorter than 32 characters
    [InlineData("Bearer 0123456789abcdef 0123456789abcdef0123456789")] // whitespace inside the token
    public async Task Malformed_credentials_are_401(string authorization)
    {
        var request = Request("GET", $"/api/v1/ledger-accounts/{SomeAccount}/balance");
        request.Headers.TryAddWithoutValidation("Authorization", authorization);

        var response = await Send(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Oversized_credential_is_401()
    {
        var response = await Send(Request("GET", $"/api/v1/ledger-accounts/{SomeAccount}/balance",
            bearer: new string('a', 600)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Expired_key_is_401()
    {
        var response = await Send(Request("GET", $"/api/v1/ledger-accounts/{SomeAccount}/balance",
            bearer: Factory.Expired.Token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_401_body_never_says_what_was_wrong()
    {
        var path = $"/api/v1/ledger-accounts/{SomeAccount}/balance";
        var responses = new[]
        {
            await Send(Request("GET", path)),                                   // no key
            await Send(Request("GET", path, bearer: RandomToken())),            // unknown key
            await Send(Request("GET", path, bearer: Factory.Expired.Token)),    // expired key
            await Send(Request("GET", path, bearer: "short")),                  // malformed key
        };

        var titles = new HashSet<string>();
        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("expired", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unknown", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("signature", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("length", text, StringComparison.OrdinalIgnoreCase);
            using var json = JsonDocument.Parse(text);
            Assert.Equal("UNAUTHORIZED", json.RootElement.GetProperty("code").GetString());
            titles.Add(json.RootElement.GetProperty("title").GetString()!);
        }
        Assert.Single(titles); // the same sentence for every cause
    }

    // A customer token (a JWT made by S1) is not a service key. S2 never accepts it, even with a valid signature.
    [Fact]
    public async Task Customer_jwt_cannot_create_a_hold()
    {
        static string Enc(object value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = new { sub = "customer-1", exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() };
        var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var signingInput = Enc(new { alg = "HS256", typ = "JWT" }) + "." + Enc(claims);
        var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(secret,
            Encoding.ASCII.GetBytes(signingInput))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var before = await Counts();

        var response = await Send(Request("POST", "/api/v1/holds", HoldBody("1000"), bearer: signingInput + "." + signature));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await Counts());
    }

    [Fact]
    public async Task Jwt_with_alg_none_cannot_create_a_hold()
    {
        static string Enc(object value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = Enc(new { alg = "none", typ = "JWT" }) + "." + Enc(new { sub = "customer-1", scope = "ledger.holds" }) + ".";
        var before = await Counts();

        var response = await Send(Request("POST", "/api/v1/holds", HoldBody("1000"), bearer: token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await Counts());
    }

    // ---------- 2. access: a valid key without the needed scope (BFLA) ----------

    [Theory]
    [InlineData("s4", "POST", "/api/v1/holds")]                                         // read-only key cannot create a hold
    [InlineData("s4", "POST", "/api/v1/ledger-accounts")]                               // read-only key cannot provision accounts
    [InlineData("s3", "POST", "/api/v1/ledger-accounts")]                               // S3 cannot provision accounts
    [InlineData("s3", "POST", "/api/v1/entries")]                                       // S3 cannot post entries directly
    [InlineData("s1", "POST", "/api/v1/holds")]                                         // S1 cannot create holds
    [InlineData("s1", "POST", "/api/v1/entries")]                                       // S1 cannot post entries directly
    [InlineData("poster", "GET", "/api/v1/ledger-accounts/11111111-1111-4111-8111-111111111111/balance")] // post key cannot read
    [InlineData("s4", "POST", "/api/v1/journal-entries/11111111-1111-4111-8111-111111111111/reverse")]
    [InlineData("s3", "POST", "/api/v1/journal-entries/11111111-1111-4111-8111-111111111111/reverse")]   // S3 never reverses
    [InlineData("reverse-not-s6", "POST", "/api/v1/journal-entries/11111111-1111-4111-8111-111111111111/reverse")] // scope without S6 identity
    [InlineData("s6", "POST", "/api/v1/holds")]                                         // S6 may only reverse
    public async Task Valid_key_without_the_needed_scope_is_403_and_changes_nothing(string key, string method, string path)
    {
        var body = path.EndsWith("/holds") ? HoldBody("1000") : "{}";
        var before = await Counts();

        var response = await Send(Request(method, path, body, Key(key).Token));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await Counts());
    }

    // Positive control: without it the 403 tests above could pass for the wrong reason (for example every key rejected).
    [Theory]
    [InlineData("s4", "GET", "/api/v1/ledger-accounts/11111111-1111-4111-8111-111111111111/balance")]
    [InlineData("s3", "GET", "/api/v1/ledger-accounts/11111111-1111-4111-8111-111111111111/balance")]
    [InlineData("s1", "GET", "/api/v1/ledger-accounts/11111111-1111-4111-8111-111111111111/balance")]
    [InlineData("s6", "GET", "/api/v1/reversal-approvals/pending")]
    public async Task Key_with_the_right_scope_gets_past_authentication(string key, string method, string path)
    {
        var response = await Send(Request(method, path, bearer: Key(key).Token));

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Health_endpoints_stay_open_without_a_key()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send(Request("GET", "/health"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(Request("GET", "/ready"))).StatusCode);
    }

    // ---------- 3. input validation ----------

    // amount.amount must be a positive whole number of rials inside the 64-bit range.
    [Theory]
    [InlineData("-7311")]
    [InlineData("0")]
    [InlineData("7311.5")]
    [InlineData("\"7311\"")]
    [InlineData("null")]
    [InlineData("9223372036854775808")] // int64 max + 1
    public async Task Bad_amount_is_400_without_echoing_the_value_and_creates_no_hold(string amount)
    {
        var before = await Counts();

        var response = await Send(Request("POST", "/api/v1/holds", HoldBody(amount), Factory.S3Holds.Token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("7311", text);
        Assert.DoesNotContain("9223372036854775808", text);
        Assert.DoesNotContain("   at ", text); // no stack trace
        Assert.Equal(before, await Counts());
    }

    [Fact]
    public async Task Wrong_currency_is_400_and_creates_no_hold()
    {
        var before = await Counts();

        var response = await Send(Request("POST", "/api/v1/holds", HoldBody("1000", "USD"), Factory.S3Holds.Token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await Counts());
    }

    [Theory]
    [InlineData("/api/v1/holds?limit=100000")]
    [InlineData("/api/v1/holds?limit=201")]
    [InlineData("/api/v1/holds?limit=0")]
    [InlineData("/api/v1/ledger-accounts/11111111-1111-4111-8111-111111111111/statement?limit=100000")]
    public async Task Limit_above_200_or_below_1_is_400(string path)
    {
        var response = await Send(Request("GET", path, bearer: Factory.S4ReadOnly.Token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = await Body(response);
        Assert.Equal("ERROR_VALIDATION", json.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Body_over_one_megabyte_is_413_and_creates_no_hold()
    {
        var before = await Counts();
        var huge = "{\"description\":\"" + new string('x', 2 * 1024 * 1024) + "\"}";

        var response = await Send(Request("POST", "/api/v1/holds", huge, Factory.S3Holds.Token));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var json = await Body(response);
        Assert.Equal("PAYLOAD_TOO_LARGE", json.RootElement.GetProperty("code").GetString());
        Assert.Equal(before, await Counts());
    }

    [Fact]
    public async Task Body_of_a_normal_size_is_still_accepted_by_the_size_limit()
    {
        var response = await Send(Request("POST", "/api/v1/holds", HoldBody("1000"), Factory.S3Holds.Token));

        Assert.NotEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    // ---------- 4. mass assignment: fields the caller must not control ----------

    [Fact]
    public async Task Extra_fields_in_the_create_account_body_are_ignored()
    {
        var accountId = Guid.NewGuid();
        var body = $$"""
            {"account_id":"{{accountId}}","account_type":"CUSTOMER","currency":"IRR",
             "posting_allowed":false,"allow_negative":true,"balance":999999,"system_code":"CLEARING"}
            """;

        var response = await Send(Request("POST", "/api/v1/ledger-accounts", body, Factory.S1Accounts.Token));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = await db.LedgerAccounts.SingleAsync(a => a.Id == accountId);
        Assert.True(account.PostingAllowed);    // the body's "false" was not applied
        Assert.False(account.AllowNegative);    // only SYSTEM accounts may be negative
        Assert.Null(account.SystemCode);
    }

    [Fact]
    public async Task System_account_cannot_be_created_through_the_api()
    {
        var accountId = Guid.NewGuid();
        var body = $$"""{"account_id":"{{accountId}}","account_type":"SYSTEM","currency":"IRR"}""";

        var response = await Send(Request("POST", "/api/v1/ledger-accounts", body, Factory.S1Accounts.Token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.LedgerAccounts.AnyAsync(a => a.Id == accountId));
    }

    // ---------- 5. browser-facing headers ----------

    [Fact]
    public async Task Unknown_origin_gets_no_cors_header()
    {
        var request = Request("GET", "/health");
        request.Headers.TryAddWithoutValidation("Origin", "https://evil.example");

        var response = await Send(request);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Preflight_from_unknown_origin_gets_no_cors_header()
    {
        var request = Request("OPTIONS", "/api/v1/holds");
        request.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");

        var response = await Send(request);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    // Positive control: the configured Blazor frontend origin is still allowed, so the tests above measure something.
    [Fact]
    public async Task Configured_frontend_origin_still_gets_its_cors_header()
    {
        var request = Request("GET", "/health");
        request.Headers.TryAddWithoutValidation("Origin", SecuredLedgerFactory.FrontendOrigin);

        var response = await Send(request);

        Assert.Equal(SecuredLedgerFactory.FrontendOrigin,
            response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    // The old React dev origin is not configured any more, so it gets nothing.
    [Fact]
    public async Task Origin_that_is_not_configured_gets_no_cors_header_even_if_it_looks_local()
    {
        var request = Request("GET", "/health");
        request.Headers.TryAddWithoutValidation("Origin", "http://localhost:5173");

        var response = await Send(request);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/api/v1/holds")] // a 401 response carries it too
    public async Task Responses_carry_nosniff(string path)
    {
        var response = await Send(Request("GET", path));

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task Swagger_is_not_served_outside_development()
    {
        var response = await Send(Request("GET", "/swagger/v1/swagger.json", bearer: Factory.S4ReadOnly.Token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
