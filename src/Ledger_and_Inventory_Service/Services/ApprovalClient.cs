using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Errors;

namespace Ledger_and_Inventory_Service.Services;

public sealed record ApprovalConsumeRequest(string CaseId, Guid EntryId, long Amount, string Currency);
public sealed record ApprovalConsumption(string ApprovalId, string CaseId, Guid EntryId, long Amount,
    string Currency, string Status, string ApprovedBy, DateTimeOffset? ApprovedAt);

public interface IApprovalClient
{
    Task<ApprovalConsumption> ConsumeAsync(string approvalId, ApprovalConsumeRequest body,
        string idempotencyKey, string correlationId, CancellationToken cancellationToken);
}

public sealed class ApprovalClient(HttpClient http, IConfiguration configuration) : IApprovalClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<ApprovalConsumption> ConsumeAsync(string approvalId, ApprovalConsumeRequest body,
        string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var baseAddress = configuration["Approvals:BaseUrl"];
        var token = configuration["Approvals:Token"];
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(token)
            || token.Any(char.IsWhiteSpace))
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Approval service is not configured");
        if (string.IsNullOrWhiteSpace(approvalId) || approvalId.Length > 128
            || string.IsNullOrWhiteSpace(body.CaseId) || body.CaseId.Length > 128
            || body.EntryId == Guid.Empty || body.Amount <= 0 || body.Currency != "IRR"
            || string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128
            || string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 64)
            throw new AppException("ERROR_VALIDATION", 400, "Invalid approval consumption request");

        try
        {
            return await ConsumeOnceAsync(baseUri, token, approvalId, body, idempotencyKey, correlationId, cancellationToken);
        }
        catch (AppException exception) when (exception.Status == 503 && !cancellationToken.IsCancellationRequested)
        {
            return await ConsumeOnceAsync(baseUri, token, approvalId, body, idempotencyKey, correlationId, cancellationToken);
        }
    }

    private async Task<ApprovalConsumption> ConsumeOnceAsync(Uri baseUri, string token, string approvalId,
        ApprovalConsumeRequest body, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(baseUri, $"/api/v1/approvals/{Uri.EscapeDataString(approvalId)}/consume"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Headers.Add("X-Correlation-ID", correlationId);
        request.Content = JsonContent.Create(body, options: Json);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                throw new AppException("APPROVAL_REJECTED", 409, "Approval was rejected");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new AppException("SERVICE_UNAVAILABLE", 503, "Approval service could not confirm consumption");
            var consumed = await response.Content.ReadFromJsonAsync<ApprovalConsumption>(Json, timeout.Token);
            if (consumed is null || consumed.ApprovalId != approvalId || consumed.CaseId != body.CaseId
                || consumed.EntryId != body.EntryId || consumed.Amount != body.Amount || consumed.Currency != body.Currency
                || consumed.Status != "CONSUMED" || string.IsNullOrWhiteSpace(consumed.ApprovedBy)
                || consumed.ApprovedAt is null || consumed.ApprovedAt == DateTimeOffset.MinValue)
                throw new AppException("SERVICE_UNAVAILABLE", 503, "Approval service returned invalid evidence");
            return consumed;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Approval service could not confirm consumption");
        }
    }
}
