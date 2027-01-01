using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Services;

public class OperationInquiryService(AppDbContext db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<TransferOperationResponse> GetTransferAsync(Guid transferId, CancellationToken ct) =>
        await ReadTransferAsync(transferId, ct)
        ?? throw new AppException("NOT_FOUND", 404, "Transfer has no committed hold");

    private async Task<TransferOperationResponse?> ReadTransferAsync(Guid transferId, CancellationToken ct)
    {
        var entries = db.JournalEntries.AsNoTracking().Include(entry => entry.Lines)
            .Include(entry => entry.ReversedByEntry)!.ThenInclude(reversal => reversal!.Lines).AsSingleQuery();
        var snapshot = await (from hold in db.Holds.AsNoTracking()
            where hold.ReferenceType == "TRANSFER" && hold.ReferenceId == transferId
            join entry in entries on hold.CapturedEntryId equals (Guid?)entry.Id into captures
            from capture in captures.DefaultIfEmpty()
            select new { Hold = hold, Capture = capture }).SingleOrDefaultAsync(ct);
        if (snapshot is null) return null;
        if (snapshot.Hold.Status == HoldStatus.Captured && snapshot.Capture is null)
            throw new AppException("CONFLICT", 409, "Captured hold is missing its journal entry");
        var now = DateTimeOffset.UtcNow;
        var state = snapshot.Capture?.ReversedByEntry is not null ? "REVERSED"
            : snapshot.Hold.Status == HoldStatus.Active && snapshot.Hold.ExpiresAt <= now ? "EXPIRED"
            : snapshot.Hold.Status.ToString().ToUpperInvariant();
        return new TransferOperationResponse(transferId, now, state, HoldService.MapToResponse(snapshot.Hold),
            snapshot.Capture is null ? null : JournalService.Map(snapshot.Capture),
            snapshot.Capture?.ReversedByEntry is null ? null : JournalService.Map(snapshot.Capture.ReversedByEntry));
    }

    public async Task<OperationInquiryResponse> GetByKeyAsync(string operation, string key, CancellationToken ct)
    {
        var scope = operation switch
        {
            "HOLD" => "create-hold", "CAPTURE" => "capture", "RELEASE" => "release-hold",
            "REVERSE" => "reverse-journal", _ => throw new AppException("ERROR_VALIDATION", 400, "Invalid operation")
        };
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw new AppException("ERROR_VALIDATION", 400, "idempotency_key is required (maximum 128 characters)");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var lockKey = scope == "capture" ? key : scope + ":" + key;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
        JsonElement response;
        Guid? transferId;
        int status;
        if (scope == "capture")
        {
            var receipt = await db.Set<IdempotencyRecord>().AsNoTracking().SingleOrDefaultAsync(row => row.Operation == scope && row.Key == key, ct)
                ?? throw new AppException("NOT_FOUND", 404, "No committed operation for this key");
            if (receipt.ResponseJson is null)
                throw new AppException("IDEMPOTENCY_RESPONSE_EXPIRED", 409, "The original response is no longer retained");
            var capture = JsonSerializer.Deserialize<CaptureHoldResponse>(receipt.ResponseJson)!;
            response = JsonSerializer.SerializeToElement(capture, Json);
            transferId = capture.Hold.TransferId;
            status = 200;
        }
        else
        {
            var receipt = await db.Set<IdempotencyRecord>().AsNoTracking()
                .SingleOrDefaultAsync(row => row.Operation == scope && row.Key == key, ct)
                ?? throw new AppException("NOT_FOUND", 404, "No committed operation for this key");
            if (receipt.ResponseJson is null)
                throw new AppException("IDEMPOTENCY_RESPONSE_EXPIRED", 409, "The original response is no longer retained",
                    "Reconcile using the original transfer identifier.");
            response = JsonSerializer.Deserialize<JsonElement>(receipt.ResponseJson);
            status = receipt.StatusCode;
            if (scope == "reverse-journal")
            {
                var reversal = response.Deserialize<JournalEntryResponse>(Json)!;
                transferId = reversal.ReferenceType == "TRANSFER" ? reversal.ReferenceId : null;
            }
            else transferId = response.Deserialize<HoldResponse>(Json)!.TransferId;
        }
        var transfer = transferId.HasValue ? await ReadTransferAsync(transferId.Value, ct) : null;
        await transaction.CommitAsync(ct);
        return new OperationInquiryResponse(operation, key, "COMMITTED", status, response, transfer);
    }
}
