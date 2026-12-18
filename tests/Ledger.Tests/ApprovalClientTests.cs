using System.Net;
using System.Text;
using System.Text.Json;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Microsoft.Extensions.Configuration;

namespace Ledger.Tests;

public class ApprovalClientTests
{
    private static readonly Guid EntryId = Guid.Parse("0192a7d0-0000-7000-8000-000000000001");
    private static readonly ApprovalConsumeRequest Body = new("case-1", EntryId, 2500000, "IRR");

    [Fact]
    public async Task Consume_sends_agreed_request_and_accepts_matching_evidence()
    {
        var handler = new StubHandler(async request =>
        {
            Assert.Equal("/api/v1/approvals/approval-1/consume", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization.Parameter);
            Assert.Equal("key-1", request.Headers.GetValues("Idempotency-Key").Single());
            Assert.Equal("correlation-1", request.Headers.GetValues("X-Correlation-ID").Single());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("case-1", json.RootElement.GetProperty("case_id").GetString());
            Assert.Equal(2500000, json.RootElement.GetProperty("amount").GetInt64());
            return JsonResponse(Evidence());
        });
        var client = Create(handler);
        var result = await client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None);
        Assert.Equal("CONSUMED", result.Status);
        Assert.Equal("operator-1", result.ApprovedBy);
    }

    [Theory]
    [InlineData("other", "case-1", "CONSUMED")]
    [InlineData("approval-1", "other", "CONSUMED")]
    [InlineData("approval-1", "case-1", "APPROVED")]
    public async Task Consume_rejects_mismatched_evidence(string approval, string caseId, string status)
    {
        var client = Create(new StubHandler(_ => Task.FromResult(JsonResponse(Evidence(approval, caseId, status)))));
        var error = await Assert.ThrowsAsync<AppException>(() =>
            client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None));
        Assert.Equal(503, error.Status);
    }

    [Theory]
    [InlineData("entry_id", "0192a7d0-0000-7000-8000-000000000002")]
    [InlineData("amount", "1")]
    [InlineData("currency", "USD")]
    [InlineData("approved_by", " ")]
    [InlineData("approved_at", "")]
    public async Task Consume_rejects_incomplete_or_mismatched_approval_details(string field, string value)
    {
        var evidence = new Dictionary<string, object?>
        {
            ["approval_id"] = "approval-1", ["case_id"] = "case-1", ["entry_id"] = EntryId,
            ["amount"] = 2500000L, ["currency"] = "IRR", ["status"] = "CONSUMED",
            ["approved_by"] = "operator-1", ["approved_at"] = "2026-12-17T15:00:00Z"
        };
        evidence[field] = field == "amount" ? long.Parse(value) : value;
        var client = Create(new StubHandler(_ => Task.FromResult(JsonResponse(JsonSerializer.Serialize(evidence)))));
        var error = await Assert.ThrowsAsync<AppException>(() =>
            client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None));
        Assert.Equal(503, error.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 409)]
    [InlineData(HttpStatusCode.Conflict, 409)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 503)]
    public async Task Consume_fails_closed_on_upstream_errors(HttpStatusCode status, int expected)
    {
        var client = Create(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(status))));
        var error = await Assert.ThrowsAsync<AppException>(() =>
            client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None));
        Assert.Equal(expected, error.Status);
    }

    [Fact]
    public async Task Consume_returns_unavailable_when_connection_fails()
    {
        var client = Create(new StubHandler(_ => throw new HttpRequestException("connection failed")));
        var error = await Assert.ThrowsAsync<AppException>(() =>
            client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None));
        Assert.Equal(503, error.Status);
    }

    [Theory]
    [InlineData("text/plain", "not json")]
    [InlineData("application/json", "{invalid")]
    public async Task Consume_fails_closed_on_invalid_success_response(string contentType, string content)
    {
        var client = Create(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, contentType)
        })));
        var error = await Assert.ThrowsAsync<AppException>(() =>
            client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None));
        Assert.Equal(503, error.Status);
    }

    [Fact]
    public async Task Consume_retries_lost_response_with_the_same_key_and_body()
    {
        var requests = new List<(string Key, string Body)>();
        var client = Create(new StubHandler(async request =>
        {
            requests.Add((request.Headers.GetValues("Idempotency-Key").Single(), await request.Content!.ReadAsStringAsync()));
            if (requests.Count == 1) throw new HttpRequestException("response lost");
            return JsonResponse(Evidence());
        }));
        var result = await client.ConsumeAsync("approval-1", Body, "key-1", "correlation-1", CancellationToken.None);
        Assert.Equal("CONSUMED", result.Status);
        Assert.Equal(2, requests.Count);
        Assert.Equal(requests[0], requests[1]);
    }

    private static ApprovalClient Create(HttpMessageHandler handler)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Approvals:BaseUrl"] = "http://localhost:8086",
            ["Approvals:Token"] = "test-token"
        };
        return new ApprovalClient(new HttpClient(handler), new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    private static string Evidence(string approval = "approval-1", string caseId = "case-1", string status = "CONSUMED") =>
        JsonSerializer.Serialize(new { approval_id = approval, case_id = caseId, entry_id = EntryId,
            amount = 2500000, currency = "IRR", status, approved_by = "operator-1", approved_at = "2026-12-17T15:00:00Z" });

    private static HttpResponseMessage JsonResponse(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
