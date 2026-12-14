using System.Data;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger_and_Inventory_Service.Services;

public class StatementService(AppDbContext db) : IStatementService
{
    private const int MaxRangeDays = 366;    
    private const int DefaultRangeDays = 30;

    private record Cursor(int Version, Guid AccountId, DateTimeOffset From, DateTimeOffset To,
        DateTimeOffset PostedAt, long EntryNumber, short LineNo);

    public async Task<StatementResponse> GetAsync(Guid accountId, StatementQuery query, CancellationToken ct)
    {
        var limit = query.Limit; 
        var cursor = query.Cursor is null ? null : Decode(query.Cursor, accountId); 
        DateTimeOffset rangeFrom, rangeTo;
        if (cursor is null)
            (rangeFrom, rangeTo) = ResolveRange(query.From, query.To);
        else
        {
            // بازه از cursor می‌آد؛ اگه کلاینت هم فرستاده، باید یکی باشه
            (rangeFrom, rangeTo) = (cursor.From, cursor.To);
            if (Boundary(query.From, endOfDay: false) is { } f && f != rangeFrom
                || Boundary(query.To, endOfDay: true) is { } t && t != rangeTo)
                throw Invalid("cursor does not match the requested range.");
        }

        try
        {
            // یک Snapshot برای هر سه کوئری
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);

            var currency = await db.LedgerAccounts.AsNoTracking()
                .Where(a => a.Id == accountId).Select(a => a.Currency).FirstOrDefaultAsync(ct)
                ?? throw new AppException("NOT_FOUND", 404, "Account not found",
                    $"No ledger account exists with id {accountId}.");

            var lines = db.JournalLines.AsNoTracking().Where(l => l.AccountId == accountId
                && l.PostedAt >= rangeFrom && l.PostedAt < rangeTo);
            if (cursor is not null)
            {
                var at = cursor.PostedAt; var number = cursor.EntryNumber; var lineNo = cursor.LineNo;
                lines = lines.Where(l => l.PostedAt < at
                    || l.PostedAt == at && l.Entry.EntryNumber < number
                    || l.PostedAt == at && l.Entry.EntryNumber == number && l.LineNo < lineNo);
            }

            var rows = await lines
                .OrderByDescending(l => l.PostedAt).ThenByDescending(l => l.Entry.EntryNumber)
                .ThenByDescending(l => l.LineNo)
                .Select(l => new
                {
                    l.EntryId, l.Entry.EntryNumber, l.LineNo, l.PostedAt, l.Direction, l.Amount,
                    l.BalanceAfter, l.Entry.EntryType, l.Entry.ReferenceId, l.Entry.Description
                })
                .Take(limit + 1).ToListAsync(ct);

            var opening = await BalanceBeforeAsync(accountId, rangeFrom, ct);
            var closing = await BalanceBeforeAsync(accountId, rangeTo, ct);
            await tx.CommitAsync(ct);

            var page = rows.Take(limit).ToList();
            string? next = null;
            if (rows.Count > limit)
            {
                var last = page[^1];
                next = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
                    new Cursor(1, accountId, rangeFrom, rangeTo, last.PostedAt, last.EntryNumber, last.LineNo)));
            }

            return new StatementResponse(accountId, rangeFrom, rangeTo,
                new MoneyDto(opening, currency), new MoneyDto(closing, currency),
                page.Select(r => new StatementItemDto(r.EntryId, r.EntryNumber, r.PostedAt,
                    r.Direction.ToString(), r.Amount, r.BalanceAfter, r.EntryType.ToString(),
                    r.ReferenceId, r.Description)).ToArray(),
                next);
        }
        catch (Exception error) when (error is NpgsqlException { IsTransient: true }
            or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
        {
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Database unavailable",
                "The statement cannot be retrieved right now.");
        }
    }

    // موجودی دفتری حساب درست قبل از لحظه‌ی bound (۰ اگه هنوز ردیفی نبود)
    private async Task<long> BalanceBeforeAsync(Guid accountId, DateTimeOffset bound, CancellationToken ct) =>
        await db.JournalLines.AsNoTracking()
            .Where(l => l.AccountId == accountId && l.PostedAt < bound)
            .OrderByDescending(l => l.PostedAt).ThenByDescending(l => l.Entry.EntryNumber)
            .ThenByDescending(l => l.LineNo)
            .Select(l => (long?)l.BalanceAfter).FirstOrDefaultAsync(ct) ?? 0;
    

    private static DateTimeOffset? Boundary(string? value, bool endOfDay) =>
        StatementRange.TryParse(value, endOfDay, out var parsed) ? parsed : null;

    private static (DateTimeOffset From, DateTimeOffset To) ResolveRange(string? from, string? to)
    {
        var end = Boundary(to, endOfDay: true) ?? DateTimeOffset.UtcNow;
        var start = Boundary(from, endOfDay: false) ?? end.AddDays(-DefaultRangeDays);
        if (start >= end) throw RangeInvalid("from must be earlier than to.");
        if (end - start > TimeSpan.FromDays(MaxRangeDays))
            throw RangeInvalid($"The range cannot exceed {MaxRangeDays} days.");
        return (start, end);
    }

    private static Cursor Decode(string value, Guid accountId)
    {
        if (value.Length > 4096) throw Invalid("cursor is invalid.");
        try
        {
            var cursor = JsonSerializer.Deserialize<Cursor>(WebEncoders.Base64UrlDecode(value));
            if (cursor is null || cursor.Version != 1 || cursor.AccountId != accountId
                || cursor.EntryNumber <= 0 || cursor.LineNo <= 0 || cursor.PostedAt == default
                || cursor.PostedAt.Offset != TimeSpan.Zero)
                throw Invalid("cursor is invalid or does not match the account.");
            return cursor;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            throw Invalid("cursor is invalid.");
        }
    }

    private static AppException Invalid(string detail) =>
        new("ERROR_VALIDATION", 400, "Invalid statement query", detail);

    private static AppException RangeInvalid(string detail) =>
        new("INVALID_DATE_RANGE", 400, "Invalid date range", detail);
}