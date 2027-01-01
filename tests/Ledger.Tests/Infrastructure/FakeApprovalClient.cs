using System.Collections.Concurrent;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;

namespace Ledger.Tests.Infrastructure;

public sealed class FakeApprovalClient : IApprovalClient
{
    private readonly ConcurrentDictionary<string, (string Key, ApprovalConsumeRequest Request)> consumed = new();
    public ConcurrentDictionary<string, bool> LoseResponseOnce { get; } = new();
    public ConcurrentDictionary<string, bool> Reject { get; } = new();
    public ConcurrentDictionary<string, TaskCompletionSource> Started { get; } = new();
    public ConcurrentDictionary<string, TaskCompletionSource> Continue { get; } = new();

    public async Task<ApprovalConsumption> ConsumeAsync(string approvalId, ApprovalConsumeRequest body,
        string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        if (Started.TryGetValue(approvalId, out var started)) started.TrySetResult();
        if (Continue.TryGetValue(approvalId, out var continuation)) await continuation.Task.WaitAsync(cancellationToken);
        if (Reject.ContainsKey(approvalId)) throw new AppException("APPROVAL_REJECTED", 409, "Approval rejected");
        var previous = consumed.GetOrAdd(approvalId, (idempotencyKey, body));
        if (previous.Key != idempotencyKey || previous.Request != body)
            throw new AppException("APPROVAL_REJECTED", 409, "Approval already consumed");
        if (LoseResponseOnce.TryRemove(approvalId, out _))
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Response lost");
        return new ApprovalConsumption(approvalId, body.CaseId, body.EntryId, body.Amount,
            body.Currency, "CONSUMED", "operator-1", DateTimeOffset.Parse("2026-12-17T15:00:00Z"));
    }
}
