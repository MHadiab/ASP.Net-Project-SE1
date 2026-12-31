using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Validators;

namespace Ledger.Tests;

[Trait("Category", "Unit")]
public class JournalEntriesTimestampTests
{
    [Theory]
    [InlineData("2026-10-31T00:00:00Z")]
    [InlineData("2026-10-31T00:00:00+00:00")]
    [InlineData("2026-10-31T00:00:00.123456+00:00")]
    public void Accepts_utc_suffixes(string value)
    {
        var (_, from) = JournalEntriesQueryValidator.ValidateAndParse(new JournalEntriesQuery(From: value));
        Assert.Equal(TimeSpan.Zero, from!.Value.Offset);
    }

    [Theory]
    [InlineData("2026-10-31T00:00:00+03:30")]
    [InlineData("2026-10-31T00:00:00-00:00")]
    [InlineData("2026-10-31T00:00:00")]
    [InlineData("2026-99-31T00:00:00+00:00")]
    public void Rejects_non_utc_or_invalid_values(string value)
    {
        Assert.Throws<AppException>(() => JournalEntriesQueryValidator.ValidateAndParse(new JournalEntriesQuery(From: value)));
    }
}
