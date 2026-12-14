using System.Globalization;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger_and_Inventory_Service.Services;

public class JournalService(AppDbContext db) : IJournalService
{
    private record Filters(DateTimeOffset? From, DateTimeOffset? To,
        JournalEntryType? EntryType, Guid? ReferenceId, Guid? AccountId);
    private record Cursor(int Version, Filters Filters, DateTimeOffset PostedAt, long EntryNumber);

    private IQueryable<JournalEntry> Entries => db.JournalEntries.AsNoTracking()
        .Include(entry => entry.Lines).Include(entry => entry.ReversedByEntry).AsSingleQuery();

    public async Task<JournalEntryResponse> GetAsync(Guid entryId, CancellationToken ct = default)
    {
        var entry = await ReadAsync(() => Entries.SingleOrDefaultAsync(entry => entry.Id == entryId, ct))
            ?? throw new AppException("NOT_FOUND", 404, "Journal entry not found");
        return Map(entry);
    }

    public async Task<PagedJournalEntries> ListAsync(JournalQuery request, CancellationToken ct = default)
    {
        if (request.Limit is < 1 or > 200) throw Invalid("limit must be between 1 and 200.");
        JournalEntryType? entryType = null;
        if (request.EntryType is not null)
        {
            if (!Enum.TryParse<JournalEntryType>(request.EntryType, out var parsed)
                || !Enum.IsDefined(parsed) || parsed.ToString() != request.EntryType)
                throw Invalid("entry_type is invalid.");
            entryType = parsed;
        }
        var filters = new Filters(ParseTime(request.From), ParseTime(request.To), entryType,
            ParseId(request.ReferenceId), ParseId(request.AccountId));
        if (filters.From.HasValue && filters.To.HasValue && filters.From >= filters.To)
            throw Invalid("from must be earlier than to.");

        var query = Entries;
        if (filters.From.HasValue) query = query.Where(entry => entry.PostedAt >= filters.From.Value);
        if (filters.To.HasValue) query = query.Where(entry => entry.PostedAt < filters.To.Value);
        if (filters.EntryType.HasValue) query = query.Where(entry => entry.EntryType == filters.EntryType.Value);
        if (filters.ReferenceId.HasValue) query = query.Where(entry => entry.ReferenceId == filters.ReferenceId.Value);
        if (filters.AccountId.HasValue)
            query = query.Where(entry => entry.Lines.Any(line => line.AccountId == filters.AccountId.Value));
        if (request.Cursor is not null)
        {
            var cursor = Decode(request.Cursor, filters);
            query = query.Where(entry => entry.PostedAt < cursor.PostedAt
                || entry.PostedAt == cursor.PostedAt && entry.EntryNumber < cursor.EntryNumber);
        }

        var entries = await ReadAsync(() => query.OrderByDescending(entry => entry.PostedAt)
            .ThenByDescending(entry => entry.EntryNumber).Take(request.Limit + 1).ToListAsync(ct));
        var hasMore = entries.Count > request.Limit;
        var page = entries.Take(request.Limit).ToArray();
        var next = hasMore ? WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
            new Cursor(1, filters, page[^1].PostedAt, page[^1].EntryNumber))) : null;
        return new PagedJournalEntries(page.Select(Map).ToArray(), next);
    }

    private static Cursor Decode(string value, Filters filters)
    {
        if (value.Length > 4096) throw Invalid("cursor is invalid.");
        try
        {
            var cursor = JsonSerializer.Deserialize<Cursor>(WebEncoders.Base64UrlDecode(value));
            if (cursor is null || cursor.Version != 1 || cursor.Filters != filters
                || cursor.EntryNumber <= 0 || cursor.PostedAt == default
                || cursor.PostedAt.Offset != TimeSpan.Zero)
                throw Invalid("cursor is invalid or does not match the filters.");
            return cursor;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            throw Invalid("cursor is invalid.");
        }
    }

    private static Guid? ParseId(string? value)
    {
        if (value is null) return null;
        if (!Guid.TryParseExact(value, "D", out var parsed) || parsed == Guid.Empty)
            throw Invalid("Identifiers must be non-empty UUIDs.");
        return parsed;
    }

    private static DateTimeOffset? ParseTime(string? value)
    {
        if (value is null) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local,
                TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran")));
        }
        if (value.Contains('T') && value.EndsWith('Z') && DateTimeOffset.TryParse(value,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            return instant.ToUniversalTime();
        throw Invalid("Dates must be yyyy-MM-dd (Asia/Tehran) or an ISO 8601 UTC timestamp ending in Z.");
    }

    internal static JournalEntryResponse Map(JournalEntry entry) => new(
        entry.Id, entry.EntryNumber, entry.EntryType.ToString(), entry.ReferenceType,
        entry.ReferenceId, entry.Description, new MoneyDto(entry.TotalAmount, entry.Currency),
        entry.PostedAt, entry.BusinessDate, entry.ReversesEntryId,
        entry.ReversedByEntry is not null, entry.CorrelationId,
        entry.Lines.OrderBy(line => line.LineNo).Select(line => new JournalLineResponse(
            line.LineNo, line.AccountId, line.Direction.ToString(), line.Amount, line.BalanceAfter)).ToArray(),
        entry.ReversalReason, entry.ReversalCaseId);

    private static AppException Invalid(string detail) =>
        new("ERROR_VALIDATION", 400, "Invalid journal query", detail);

    private static async Task<TResult> ReadAsync<TResult>(Func<Task<TResult>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception error) when (error is NpgsqlException { IsTransient: true }
            or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
        {
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Database unavailable",
                "Journal entries cannot be retrieved right now.");
        }
    }
}
