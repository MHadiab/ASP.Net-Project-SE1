using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ledger.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class RuntimeServiceAuthTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Runtime_credentials_authorize_only_their_expected_operations()
    {
        var s1 = new string('1', 40);
        var s3 = new string('3', 40);
        var s4 = new string('4', 40);
        var s6 = new string('6', 40);
        using var host = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceAuth:Enabled"] = "true",
                ["S1_TO_S2_SERVICE_TOKEN"] = s1,
                ["S3_TO_S2_SERVICE_TOKEN"] = s3,
                ["S4_TO_S2_SERVICE_TOKEN"] = s4,
                ["S6_TO_S2_SERVICE_TOKEN"] = s6
            })));
        using var client = host.CreateClient();
        const string journal = "/api/v1/journal-entries?limit=1";
        using var anonymous = await client.GetAsync(journal);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('x', 40));
        using var invalid = await client.GetAsync(journal);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        foreach (var token in new[] { s1, s3, s4, s6 })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.GetAsync(journal);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", s6);
        using var report = await client.GetAsync("/api/v1/reports/trial-balance");
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using var s6Hold = await client.PostAsJsonAsync("/api/v1/holds", new { });
        Assert.Equal(HttpStatusCode.Forbidden, s6Hold.StatusCode);
        using var s6Reverse = await client.PostAsJsonAsync($"/api/v1/journal-entries/{Guid.NewGuid()}/reverse", new { });
        Assert.NotEqual(HttpStatusCode.Forbidden, s6Reverse.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, s6Reverse.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", s4);
        using var s4Reverse = await client.PostAsJsonAsync($"/api/v1/journal-entries/{Guid.NewGuid()}/reverse", new { });
        Assert.Equal(HttpStatusCode.Forbidden, s4Reverse.StatusCode);
        using var s4Account = await client.PostAsJsonAsync("/api/v1/accounts", new { });
        Assert.Equal(HttpStatusCode.Forbidden, s4Account.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", s1);
        using var s1Account = await client.PostAsJsonAsync("/api/v1/accounts", new { });
        Assert.Equal(HttpStatusCode.BadRequest, s1Account.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", s3);
        using var s3Hold = await client.PostAsJsonAsync("/api/v1/holds", new { });
        Assert.Equal(HttpStatusCode.BadRequest, s3Hold.StatusCode);
    }
}
