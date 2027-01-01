using System.Net;
using System.Text;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Enums;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;
using Ledger.Tests.Infrastructure;
namespace Ledger.Tests;

public class S1ContractApiTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres =
        new PostgreSqlBuilder("postgres:17").Build();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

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

    private static StringContent Json(string raw) =>
        new(raw, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Startup_creates_clearing_account_and_balance()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var clearing = await db.LedgerAccounts.Include(account => account.Balance)
            .SingleAsync(account => account.SystemCode == SystemAccountCode.CLEARING);

        Assert.Equal(SystemAccountSeed.ClearingAccountId, clearing.Id);
        Assert.NotNull(clearing.Balance);
        Assert.Equal(0, clearing.Balance.BookBalance);
    }

    private Task<HttpResponseMessage> Register(string rawBody, string? key = "k-1")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/accounts")
        {
            Content = Json(rawBody)
        };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Status(string id, string rawBody) =>
        _client.SendAsync(new HttpRequestMessage(
            HttpMethod.Patch, $"/api/v1/accounts/{id}/status")
        {
            Content = Json(rawBody)
        });

    private static string Body(Guid id) => $"{{\"account_id\":\"{id}\"}}";

    private static async Task AssertProblem(
        HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json",
            response.Content.Headers.ContentType?.MediaType);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(code, root.GetProperty("code").GetString());
    }

    private async Task<bool> PostingAllowed(Guid id)
    {
        var response = await _client.GetAsync($"/api/v1/ledger-accounts/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return root.GetProperty("posting_allowed").GetBoolean();
    }

    [Fact]
    public async Task Register_returns_204_and_account_is_open_for_posting()
    {
        var id = Guid.CreateVersion7();

        var response = await Register(Body(id));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(await PostingAllowed(id));
    }

    [Fact]
    public async Task Register_same_key_and_same_body_returns_204_again()
    {
        var id = Guid.CreateVersion7();

        Assert.Equal(HttpStatusCode.NoContent, (await Register(Body(id), "same")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Register(Body(id), "same")).StatusCode);
    }

    [Fact]
    public async Task Register_same_account_with_new_key_returns_204()
    {
        var id = Guid.CreateVersion7();

        Assert.Equal(HttpStatusCode.NoContent, (await Register(Body(id), "key-a")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Register(Body(id), "key-b")).StatusCode);
    }

    [Fact]
    public async Task Register_same_key_with_other_body_returns_409()
    {
        await Register(Body(Guid.CreateVersion7()), "reused");

        var response = await Register(Body(Guid.CreateVersion7()), "reused");

        await AssertProblem(response, HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");
    }

    [Fact]
    public async Task Register_without_idempotency_key_returns_400()
    {
        var response = await Register(Body(Guid.CreateVersion7()), key: null);

        await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"account_id\":\"not-a-uuid\"}")]
    [InlineData("{\"account_id\":\"0192a7e4-6b1d-7c3e-9a41-2f5d8e0b7c11\",\"extra\":1}")]
    [InlineData("")]
    public async Task Register_with_bad_body_returns_400(string rawBody)
    {
        var response = await Register(rawBody);

        await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
    }

    [Fact]
    public async Task Status_false_then_true_returns_204_and_changes_flag()
    {
        var id = Guid.CreateVersion7();
        await Register(Body(id));

        Assert.Equal(HttpStatusCode.NoContent, (await Status(id.ToString(), "{\"active\":false}")).StatusCode);
        Assert.False(await PostingAllowed(id));

        Assert.Equal(HttpStatusCode.NoContent, (await Status(id.ToString(), "{\"active\":false}")).StatusCode);
        Assert.False(await PostingAllowed(id));

        Assert.Equal(HttpStatusCode.NoContent, (await Status(id.ToString(), "{\"active\":true}")).StatusCode);
        Assert.True(await PostingAllowed(id));
    }

    [Fact]
    public async Task Status_of_unknown_account_returns_404()
    {
        var response = await Status(Guid.CreateVersion7().ToString(), "{\"active\":true}");

        await AssertProblem(response, HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"active\":\"yes\"}")]
    [InlineData("{\"active\":true,\"reason\":\"x\"}")]
    [InlineData("")]
    public async Task Status_with_bad_body_returns_400(string rawBody)
    {
        var id = Guid.CreateVersion7();
        await Register(Body(id));

        var response = await Status(id.ToString(), rawBody);

        await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
    }

    [Fact]
    public async Task Status_with_malformed_account_id_returns_400()
    {
        var response = await Status("not-a-uuid", "{\"active\":true}");

        await AssertProblem(response, HttpStatusCode.BadRequest, "VALIDATION_ERROR");
    }

    [Fact]
    public async Task Correlation_id_is_echoed_on_204()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/accounts")
        {
            Content = Json(Body(Guid.CreateVersion7()))
        };
        request.Headers.Add("Idempotency-Key", "corr");
        request.Headers.Add("X-Correlation-ID", "s1-corr-1");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("s1-corr-1", response.Headers.GetValues("X-Correlation-ID").Single());
    }
}
