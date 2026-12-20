using Ledger_and_Inventory_Service.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Ledger.Tests;

public class RedMetricsTests
{
    [Fact]
    public async Task Scrape_uses_one_template_for_two_ids_and_includes_slo_bucket()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseRouting();
        RedMetrics.Install(app);
        app.MapGet("/api/probe/{id}", () => Results.NoContent());
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var id in new[] { "probe-alpha", "probe-beta" })
        {
            using var response = await client.GetAsync($"/api/probe/{id}");
            response.EnsureSuccessStatusCode();
        }
        var text = await client.GetStringAsync("/metrics");
        Assert.DoesNotContain("probe-alpha", text);
        Assert.DoesNotContain("probe-beta", text);
        var lines = text.Split('\n').Where(line => line.Contains("route=\"/api/probe/{id}\"") &&
            line.Contains("method=\"GET\"") && line.Contains("status=\"204\"")).ToArray();
        Assert.Contains(lines, line => line.StartsWith("http_request_duration_seconds_bucket{") && line.Contains("le=\"0.2\""));
        Assert.Contains(lines, line => line.StartsWith("http_request_duration_seconds_count{") && line.TrimEnd().EndsWith(" 2"));
    }
}
