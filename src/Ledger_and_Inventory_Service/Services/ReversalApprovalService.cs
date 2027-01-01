using System.Security.Cryptography;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Services;

public sealed record PendingReversalApproval(string IdempotencyKey, string ApprovalId, Guid EntryId,
    string RequestJson, string InitiatedBy, string CorrelationId, DateTimeOffset CreatedAt, string? LastFailureCode);

public sealed class ReversalApprovalService(AppDbContext db, IApprovalClient approvals)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task PrepareAsync(Guid entryId, ReverseEntryRequest request, string? key,
        string initiatedBy, string correlationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw new AppException("ERROR_VALIDATION", 400, "Idempotency-Key is required (maximum 128 characters)");

        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { entryId, request }, Json)));
        var existingHash = await db.Database.SqlQuery<string>($"""
            SELECT request_hash AS "Value" FROM reversal_approval_operations WHERE idempotency_key = {key}
            """).SingleOrDefaultAsync(ct);
        if (existingHash is not null && existingHash != hash)
            throw new AppException("IDEMPOTENCY_KEY_REUSED", 409, "Idempotency key reused with a different request");

        if (string.IsNullOrWhiteSpace(request.Reason)
            || request.Reason.Length > 300 || string.IsNullOrWhiteSpace(request.CaseId) || request.CaseId.Length > 128
            || string.IsNullOrWhiteSpace(request.ApprovalId) || request.ApprovalId.Length > 128
            || request.ApprovalId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')
            || request.EntryId != entryId || request.Amount is null || request.Amount.Amount <= 0
            || request.Amount.Currency != "IRR")
            throw new AppException("ERROR_VALIDATION", 400, "Reverse requires matching entry_id, amount, case_id, approval_id and reason");

        var original = await db.JournalEntries.AsNoTracking().SingleOrDefaultAsync(row => row.Id == entryId, ct)
            ?? throw new AppException("NOT_FOUND", 404, "Journal entry not found");
        if (original.EntryType == Ledger_and_Inventory_Service.Entities.JournalEntryType.REVERSAL)
            throw new AppException("ENTRY_NOT_REVERSIBLE", 409, "A reversal entry cannot be reversed");
        if (original.TotalAmount != request.Amount.Amount || original.Currency != request.Amount.Currency)
            throw new AppException("ERROR_VALIDATION", 400, "Amount must match the full original journal amount");

        var requestJson = JsonSerializer.Serialize(request, Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO reversal_approval_operations
                (idempotency_key, approval_id, entry_id, request_hash, request_json, initiated_by, correlation_id, created_at)
            VALUES ({key}, {request.ApprovalId}, {entryId}, {hash}, CAST({requestJson} AS jsonb),
                {initiatedBy}, {correlationId}, {DateTimeOffset.UtcNow})
            ON CONFLICT DO NOTHING
            """, ct);
        var existing = await db.Database.SqlQuery<string>($"""
            SELECT request_hash AS "Value" FROM reversal_approval_operations WHERE idempotency_key = {key}
            """).SingleOrDefaultAsync(ct);
        if (existing is null)
            throw new AppException("APPROVAL_ALREADY_USED", 409, "Approval is associated with another operation");
        if (existing != hash)
            throw new AppException("IDEMPOTENCY_KEY_REUSED", 409, "Idempotency key reused with a different request");
    }

    public async Task<T> WithEntryLockAsync<T>(Guid entryId, Func<Task<T>> action, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var lockKey = "approval-reverse:" + entryId;
        var acquired = false;
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({lockKey}, 0))", ct);
            acquired = true;
            return await action();
        }
        finally
        {
            if (acquired)
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({lockKey}, 0))", CancellationToken.None);
            await db.Database.CloseConnectionAsync();
        }
    }

    public async Task<ApprovalConsumption> ConsumeAsync(Guid entryId, ReverseEntryRequest request, string key,
        string correlationId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Approval consumption must run outside the posting transaction.");
        if (await db.JournalEntries.AsNoTracking().AnyAsync(entry => entry.ReversesEntryId == entryId, ct))
            throw new AppException("ENTRY_ALREADY_REVERSED", 409, "The entry has already been reversed");
        return await approvals.ConsumeAsync(request.ApprovalId!,
            new ApprovalConsumeRequest(request.CaseId!, entryId, request.Amount!.Amount, request.Amount.Currency),
            key, correlationId, ct);
    }

    public async Task CompleteAsync(string key, Guid reversalId, ApprovalConsumption evidence, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Approval completion requires the posting transaction.");
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE reversal_approval_operations
            SET completed_at = {DateTimeOffset.UtcNow}, reversal_id = {reversalId},
                approved_by = {evidence.ApprovedBy}, approved_at = {evidence.ApprovedAt}
            WHERE idempotency_key = {key} AND completed_at IS NULL
            """, ct);
        if (updated != 1)
            throw new AppException("CONFLICT", 409, "Approval operation is already completed");
    }

    public Task<int> MarkInsufficientFundsAsync(string key, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE reversal_approval_operations SET last_failure_code = 'INSUFFICIENT_FUNDS'
            WHERE idempotency_key = {key} AND completed_at IS NULL
            """, ct);

    public Task<List<PendingReversalApproval>> GetPendingAsync(CancellationToken ct, int offset = 0) =>
        db.Database.SqlQuery<PendingReversalApproval>($"""
            SELECT idempotency_key AS "IdempotencyKey", approval_id AS "ApprovalId", entry_id AS "EntryId",
                   request_json::text AS "RequestJson", initiated_by AS "InitiatedBy",
                   correlation_id AS "CorrelationId", created_at AS "CreatedAt", last_failure_code AS "LastFailureCode"
            FROM reversal_approval_operations WHERE completed_at IS NULL
            ORDER BY created_at, idempotency_key LIMIT 100 OFFSET {offset}
            """).ToListAsync(ct);
}
