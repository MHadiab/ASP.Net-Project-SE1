using System.Globalization;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Security;
using Ledger_and_Inventory_Service.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
[Authorize(Policy = ServicePermissions.Read)]
[Route("api/v1/reports")]
public class ReportsController(TrialBalanceService reports) : ControllerBase
{
    [HttpGet("trial-balance")]
    public async Task<IActionResult> TrialBalance([FromQuery(Name = "as_of_date")] string? value,
        CancellationToken ct)
    {
        DateOnly date;
        if (!Request.Query.TryGetValue("as_of_date", out var dates))
            date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
                TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran")));
        else if (dates.Count != 1 || !DateOnly.TryParseExact(value, "yyyy-MM-dd",
                     CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            throw new AppException("ERROR_VALIDATION", 400, "Invalid as_of_date",
                "Supply one business date in yyyy-MM-dd format.");

        return Ok(await reports.GetAsync(date, ct));
    }
}
