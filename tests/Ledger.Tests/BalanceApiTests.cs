using System.Net;
using System.Text;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Ledger.Tests.Infrastructure;
using Xunit;

namespace Ledger.Tests;

public class BalanceApiTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres =
        new PostgreSqlBuilder("postgres:17").Build();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        _factory = new CustomWebApplicationFactory(_postgres.GetConnectionString());
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }
    public async Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        await _postgres.DisposeAsync();
    }

    private static StringContent JsonBody(object body) =>
        new(JsonSerializer.Serialize(body, JsonOptions),
            Encoding.UTF8,
            "application/json");

    // The account is created the way S1 does it: POST /api/v1/accounts
    private async Task<Guid> CreateAccountAsync()
    {
        var id = Guid.CreateVersion7();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/accounts")
        {
            Content = JsonBody(new { account_id = id })
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return id;
    }

    private async Task SetBalancesAsync(Guid accountId, long book, long held)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var row = await db.AccountBalances
            .SingleAsync(b => b.AccountId == accountId);
        row.BookBalance = book;
        row.HeldAmount = held;
        await db.SaveChangesAsync();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact]
    public async Task Get_balance_of_new_account_returns_200_with_zero_amounts()
    {
        var id = await CreateAccountAsync();

        var response = await _client.GetAsync($"/api/v1/ledger-accounts/{id}/balance");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var root = await ReadJsonAsync(response);
        Assert.Equal(id.ToString(), root.GetProperty("account_id").GetString());
        Assert.Equal(0, root.GetProperty("book").GetProperty("amount").GetInt64());
        Assert.Equal(0, root.GetProperty("held").GetProperty("amount").GetInt64());
        Assert.Equal(0, root.GetProperty("available").GetProperty("amount").GetInt64());
        Assert.Equal("IRR", root.GetProperty("book").GetProperty("currency").GetString());
        Assert.True(root.TryGetProperty("as_of", out _));
    }

    [Fact]
    public async Task Get_balance_returns_book_held_and_available()
    {
        var id = await CreateAccountAsync();
        await SetBalancesAsync(id, book: 10_000_000, held: 2_500_000);

        var response = await _client.GetAsync($"/api/v1/ledger-accounts/{id}/balance");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var root = await ReadJsonAsync(response);
        Assert.Equal(10_000_000, root.GetProperty("book").GetProperty("amount").GetInt64());
        Assert.Equal(2_500_000, root.GetProperty("held").GetProperty("amount").GetInt64());
        Assert.Equal(7_500_000, root.GetProperty("available").GetProperty("amount").GetInt64());
    }

    [Fact]
    public async Task Get_balance_still_works_when_posting_is_blocked()
    {
        var id = await CreateAccountAsync();

        var status = await _client.SendAsync(
            new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/accounts/{id}/status")
            {
                Content = JsonBody(new { active = false })
            });
        Assert.Equal(HttpStatusCode.NoContent, status.StatusCode);

        var response = await _client.GetAsync($"/api/v1/ledger-accounts/{id}/balance");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Get_balance_of_unknown_account_returns_404_problem_details()
    {
        var response = await _client.GetAsync(
            $"/api/v1/ledger-accounts/{Guid.CreateVersion7()}/balance");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(
            "application/problem+json",
            response.Content.Headers.ContentType?.MediaType);

        var root = await ReadJsonAsync(response);
        Assert.Equal("NOT_FOUND", root.GetProperty("code").GetString());
        Assert.Equal(404, root.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Get_balance_with_invalid_id_returns_404()
    {
        var response = await _client.GetAsync(
            "/api/v1/ledger-accounts/not-a-uuid/balance");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_balance_echoes_correlation_id_header()
    {
        var id = await CreateAccountAsync();

        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/ledger-accounts/{id}/balance");
        request.Headers.Add("X-Correlation-ID", "balance-test-1");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "balance-test-1",
            response.Headers.GetValues("X-Correlation-ID").Single());
    }
}