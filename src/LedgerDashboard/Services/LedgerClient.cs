using System.Text;
using System.Text.Json.Nodes;

namespace LedgerDashboard.Services;

public record LedgerResult(bool Success, int Status, JsonNode? Data, string? Error, string? CorrelationId);

public class LedgerClient(HttpClient http)
{
    public async Task<LedgerResult> Get(string path) => await Send(HttpMethod.Get, path, null, null, Guid.NewGuid().ToString());

    public async Task<LedgerResult> Send(HttpMethod method, string path, string? body, string? key, string correlationId)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);
            if (key is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            JsonNode? data = null;
            try { if (!string.IsNullOrWhiteSpace(text)) data = JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
            var correlation = response.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.FirstOrDefault() : correlationId;
            return new(response.IsSuccessStatusCode, (int)response.StatusCode, data,
                response.IsSuccessStatusCode ? null : (data as JsonObject)?["detail"]?.ToString() ?? (data as JsonObject)?["title"]?.ToString() ?? $"HTTP {(int)response.StatusCode}", correlation);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return new(false, 0, null, "ارتباط با سرویس برقرار نشد یا پاسخ به‌موقع دریافت نشد.", correlationId);
        }
    }
}
