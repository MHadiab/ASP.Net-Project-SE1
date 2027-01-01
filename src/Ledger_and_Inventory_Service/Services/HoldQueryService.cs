using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger_and_Inventory_Service.Services;

// سمت خواندنِ Holdها: فقط‌خواندنی، بدون تراکنش و بدون قفل، پس روی مسیر لحظه‌ای انتقال اثر نمی‌گذارد.
public class HoldQueryService(AppDbContext db) : IHoldQueryService
{
    // cursor فیلترها را هم حمل می‌کند تا با فیلتر دیگری قابل‌استفاده نباشد
    private record Cursor(int Version, Guid? AccountId, string? Status, Guid? TransferId,
        DateTimeOffset CreatedAt, Guid Id);

    public async Task<PagedHoldsResponse> ListAsync(HoldListQuery query, CancellationToken ct)
    {
        HoldStatus? status = query.Status is null ? null : Enum.Parse<HoldStatus>(query.Status, ignoreCase: true);
        var statusName = status?.ToString().ToUpperInvariant();
        var cursor = query.Cursor is null ? null : Decode(query.Cursor, query, statusName);
        var now = DateTimeOffset.UtcNow;

        var holds = db.Holds.AsNoTracking().AsQueryable();
        if (query.AccountId is { } accountId) holds = holds.Where(h => h.AccountId == accountId);
        if (status == HoldStatus.Active) holds = holds.Where(h => h.Status == HoldStatus.Active && h.ExpiresAt > now);
        else if (status == HoldStatus.Expired) holds = holds.Where(h => h.Status == HoldStatus.Expired || h.Status == HoldStatus.Active && h.ExpiresAt <= now);
        else if (status is { } wanted) holds = holds.Where(h => h.Status == wanted);
        if (query.TransferId is { } transferId) holds = holds.Where(h => h.ReferenceId == transferId);
        if (cursor is not null)
        {
            var at = cursor.CreatedAt;
            var id = cursor.Id;
            holds = holds.Where(h => h.CreatedAt < at || h.CreatedAt == at && h.Id.CompareTo(id) < 0);
        }

        try
        {
            // جدید به قدیم؛ Id شکستن تساوی را تضمین می‌کند (دو Hold با یک زمان نه جا می‌افتند نه تکرار می‌شوند)
            var rows = await holds
                .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id)
                .Take(query.Limit + 1).ToListAsync(ct);

            var page = rows.Take(query.Limit).ToList();
            string? next = null;
            if (rows.Count > query.Limit)
            {
                var last = page[^1];
                next = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
                    new Cursor(1, query.AccountId, statusName, query.TransferId, last.CreatedAt, last.Id)));
            }

            return new PagedHoldsResponse(page.Select(hold => HoldService.MapToResponse(hold, now)).ToArray(), next);
        }
        catch (Exception error) when (error is NpgsqlException { IsTransient: true }
            or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
        {
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Database unavailable",
                "The holds cannot be retrieved right now.");
        }
    }

    private static Cursor Decode(string value, HoldListQuery query, string? statusName)
    {
        if (value.Length > 4096) throw Invalid("cursor is invalid.");
        try
        {
            var cursor = JsonSerializer.Deserialize<Cursor>(WebEncoders.Base64UrlDecode(value));
            if (cursor is null || cursor.Version != 1 || cursor.Id == Guid.Empty
                || cursor.CreatedAt == default || cursor.CreatedAt.Offset != TimeSpan.Zero)
                throw Invalid("cursor is invalid.");
            if (cursor.AccountId != query.AccountId || cursor.Status != statusName
                || cursor.TransferId != query.TransferId)
                throw Invalid("cursor does not match the requested filters.");
            return cursor;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            throw Invalid("cursor is invalid.");
        }
    }

    private static AppException Invalid(string detail) =>
        new("ERROR_VALIDATION", 400, "Invalid hold query", detail);
}
