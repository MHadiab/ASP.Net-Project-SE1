using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Security;
using Ledger_and_Inventory_Service.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
[Authorize(Policy = ServicePermissions.Reverse)]
public class ReverseController(ReverseService reverse, IdempotencyService idempotency) : ControllerBase
{
    [HttpPost("api/v1/journal-entries/{entryId}/reverse")]
    public async Task<IActionResult> Reverse(string entryId, ReverseEntryRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        if (!Guid.TryParseExact(entryId, "D", out var parsed) || parsed == Guid.Empty)
            throw new AppException("ERROR_VALIDATION", 400, "entryId must be a non-empty UUID");
        var response = await idempotency.ExecuteAsync("reverse-journal", key, new { entryId = parsed, request }, 201,
            () => reverse.ReverseAsync(parsed, request, HttpContext.TraceIdentifier, ct), ct);
        return StatusCode(201, response);
    }
}
