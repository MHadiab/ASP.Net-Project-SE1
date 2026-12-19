using System.Net;
using System.Text;
using LedgerDashboard.Services;

namespace LedgerDashboard.Tests;

public class LedgerClientTests
{
    [Fact]
    public async Task RetriesPreserveBodyAndRequestHeaders()
    {
        var observed = new List<(string Path, string Body, string Key, string Correlation)>();
        var handler = new StubHandler(async request =>
        {
            observed.Add((request.RequestUri!.PathAndQuery, await request.Content!.ReadAsStringAsync(),
                request.Headers.GetValues("Idempotency-Key").Single(), request.Headers.GetValues("X-Correlation-ID").Single()));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ACTIVE\"}") };
        });
        var client = new LedgerClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8082/") });
        const string body = "{\"amount\":2500}";
        await client.Send(HttpMethod.Post, "api/v1/holds", body, "same-key", "same-correlation");
        await client.Send(HttpMethod.Post, "api/v1/holds", body, "same-key", "same-correlation");
        Assert.Equal(2, observed.Count);
        Assert.Equal(observed[0], observed[1]);
        Assert.Equal(("/api/v1/holds", body, "same-key", "same-correlation"), observed[0]);
    }

    [Fact]
    public async Task ProblemDetailsAndCorrelationArePreserved()
    {
        var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            { Content = new StringContent("{\"detail\":\"Insufficient funds\",\"code\":\"INSUFFICIENT_FUNDS\"}", Encoding.UTF8, "application/problem+json") };
            response.Headers.Add("X-Correlation-ID", "server-id");
            return Task.FromResult(response);
        });
        var client = new LedgerClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8082/") });
        var result = await client.Get("api/v1/holds");
        Assert.False(result.Success);
        Assert.Equal(422, result.Status);
        Assert.Equal("Insufficient funds", result.Error);
        Assert.Equal("server-id", result.CorrelationId);
        Assert.Equal("INSUFFICIENT_FUNDS", result.Data!["code"]!.ToString());
    }

    [Fact]
    public async Task NonObjectErrorBodyFallsBackToStatus()
    {
        var client = new LedgerClient(new HttpClient(new StubHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("[]") }))) { BaseAddress = new Uri("http://localhost:8082/") });
        var result = await client.Get("ready");
        Assert.False(result.Success);
        Assert.Equal("HTTP 502", result.Error);
    }

    [Fact]
    public async Task ConnectionFailureIsReportedWithoutInventingAResult()
    {
        var client = new LedgerClient(new HttpClient(new StubHandler(_ => throw new HttpRequestException("offline"))) { BaseAddress = new Uri("http://localhost:8082/") });
        var result = await client.Send(HttpMethod.Post, "api/v1/holds", "{}", "key", "correlation");
        Assert.False(result.Success);
        Assert.Equal(0, result.Status);
        Assert.Null(result.Data);
        Assert.Equal("correlation", result.CorrelationId);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
    }
}
