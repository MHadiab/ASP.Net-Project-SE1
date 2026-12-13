using System.Globalization;

namespace Ledger_and_Inventory_Service.Services;

public static class StatementRange
{
    private static readonly TimeZoneInfo Tehran = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran");

    // تاریخ ساده = مرز روز تهران (endOfDay: شروع روز بعد)؛ timestamp = لحظه‌ی UTC
    public static bool TryParse(string? value, bool endOfDay, out DateTimeOffset result)
    {
        result = default;
        if (value is null) return false;
        try
        {
            if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                var local = (endOfDay ? date.AddDays(1) : date).ToDateTime(TimeOnly.MinValue);
                if (Tehran.IsInvalidTime(local)) local = local.AddHours(1);
                result = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, Tehran));
                return true;
            }
            if (value.Contains('T') && value.EndsWith('Z') && DateTimeOffset.TryParse(value,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            {
                result = instant.ToUniversalTime();
                return true;
            }
        }
        catch (ArgumentException) { }       // تاریخ‌های خارج از محدوده مثل 9999-12-31
        return false;
    }
}