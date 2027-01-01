using System.Security.Cryptography;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ledger_and_Inventory_Service.Services;

public class IdempotencyService(AppDbContext db)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<TResponse?> GetCaptureReplayAsync<TResponse>(string key, string hash, CancellationToken ct)
        where TResponse : class
    {
        var record = await db.Set<IdempotencyRecord>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Operation == "capture" && row.Key == key, ct);
        if (record is null) return null;
        if (record.RequestHash != hash)
            throw new AppException("IDEMPOTENCY_KEY_REUSED", 409, "Idempotency key reused with a different request");
        if (record.ResponseJson is null)
            throw new AppException("IDEMPOTENCY_RESPONSE_EXPIRED", 409, "The original response is no longer retained");
        return JsonSerializer.Deserialize<TResponse>(record.ResponseJson)!;
    }

    internal void StoreCaptureResponse<TResponse>(string key, string hash, TResponse response)
    {
        db.Set<IdempotencyRecord>().Add(new IdempotencyRecord
        {
            Operation = "capture", Key = key, RequestHash = hash,
            ResponseJson = JsonSerializer.Serialize(response), StatusCode = 200,
            CreatedAt = DateTimeOffset.UtcNow, RetainUntil = DateTimeOffset.MaxValue
        });
    }

    public async Task<TResponse?> GetReplayAsync<TRequest, TResponse>(string operation, string key,
        TRequest request, CancellationToken ct) where TResponse : class
    {
        var record = await db.Set<IdempotencyRecord>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Operation == operation && row.Key == key, ct);
        if (record is null) return null;
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Json)));
        if (record.RequestHash != hash)
            throw new AppException("IDEMPOTENCY_KEY_REUSED", 409, "Idempotency key reused with a different request");
        return DeserializeReplay<TResponse>(record);
    }

    public async Task<TResponse> ExecuteAsync<TRequest, TResponse>(string operation, string? key,
        TRequest request, int statusCode, Func<Task<TResponse>> action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw new AppException("ERROR_VALIDATION", 400, "Idempotency-Key is required (maximum 128 characters)");
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Idempotency requires a clean context and owns its transaction.");

        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Json)));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({operation + ":" + key}, 0))", ct);
            var now = DateTimeOffset.UtcNow;
            var retainUntil = now.AddHours(24);
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO idempotency_keys
                    (operation, key, request_hash, status_code, created_at, retain_until)
                VALUES ({operation}, {key}, {hash}, {statusCode}, {now}, {retainUntil})
                ON CONFLICT (operation, key) DO NOTHING
                """, ct);
            var record = await db.Set<IdempotencyRecord>()
                .SingleAsync(row => row.Operation == operation && row.Key == key, ct);
            if (record.RequestHash != hash)
                throw new AppException("IDEMPOTENCY_KEY_REUSED", 409,
                    "Idempotency key reused with a different request");
            if (inserted == 0)
            {
                var replay = DeserializeReplay<TResponse>(record);
                await transaction.CommitAsync(ct);
                return replay;
            }
            var result = await action();
            record.ResponseJson = JsonSerializer.Serialize(result, Json);
            record.RetainUntil = DateTimeOffset.UtcNow.AddHours(24);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch
        {
            if (transaction.GetDbTransaction().Connection is not null)
            {
                try { await transaction.RollbackAsync(CancellationToken.None); }
                catch (InvalidOperationException) { }
            }
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private static TResponse DeserializeReplay<TResponse>(IdempotencyRecord record)
    {
        if (record.ResponseJson is null)
            throw new AppException("IDEMPOTENCY_RESPONSE_EXPIRED", 409, "The original response is no longer retained",
                "The operation will not be executed again. Reconcile using the original transfer identifier.");
        return JsonSerializer.Deserialize<TResponse>(record.ResponseJson, Json)!;
    }
}
