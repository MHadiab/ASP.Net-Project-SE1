using System.Net;
using System.Text.Json.Nodes;
using LedgerDashboard.Components;
using LedgerDashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LedgerDashboard.Tests;

public class ResultViewTests
{
    [Theory]
    [InlineData(true, "برقرار")]
    [InlineData(false, "بررسی شود")]
    public async Task TrialBalanceDisplaysActualBalanceStatus(bool balanced, string expected)
    {
        var data = JsonNode.Parse($$"""{"total_debit":100,"total_credit":100,"is_balanced":{{balanced.ToString().ToLowerInvariant()}},"accounts":[]}""");
        var html = await Render(new(true, 200, data, null, "id"));
        Assert.Contains(expected, html);
        Assert.Contains("100", html);
    }

    [Fact]
    public async Task StatementShowsOpeningAndClosingBalancesEvenWhenNoLines()
    {
        var data = JsonNode.Parse("""{"opening_balance":{"amount":100,"currency":"IRR"},"closing_balance":{"amount":200,"currency":"IRR"},"items":[]}""");
        var html = await Render(new(true, 200, data, null, "id"));
        Assert.Contains("100 IRR", html);
        Assert.Contains("200 IRR", html);
        Assert.Contains("موردی برای نمایش وجود ندارد", html);
    }

    [Fact]
    public async Task BalanceIsRenderedAsMoneyRatherThanJson()
    {
        var data = JsonNode.Parse("""{"book":{"amount":750000,"currency":"IRR"}}""");
        var html = await Render(new(true, 200, data, null, "id"));
        Assert.Contains("750,000 IRR", html);
        Assert.DoesNotContain("<pre", html);
    }

    private static async Task<string> Render(LedgerResult result)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ResultView>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Result"] = result }));
            return WebUtility.HtmlDecode(output.ToHtmlString());
        });
    }
}
