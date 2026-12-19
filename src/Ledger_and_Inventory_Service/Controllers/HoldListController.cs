using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Security;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Ledger_and_Inventory_Service.Validators;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

// جدا از HoldsController: آنجا مجوز کلاس «ledger.holds» است، ولی فهرست فقط‌خواندنی است و با «ledger.read» کار می‌کند
// (S6 و داشبورد فقط خواندن دارند).
[ApiController]
[Authorize(Policy = ServicePermissions.Read)]
[Route("api/v1/holds")]
public class HoldListController(IHoldQueryService holds) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(PagedHoldsResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public async Task<IActionResult> List(
        [FromQuery(Name = "account_id")] Guid? accountId,
        [FromQuery] string? status,
        [FromQuery(Name = "transfer_id")] Guid? transferId,
        [FromQuery] string? cursor,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct,
        [FromQuery] int limit = 50)
    {
        if (correlationId is not null && (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 64))
            throw new AppException("ERROR_VALIDATION", 400, "Invalid X-Correlation-ID");
        HttpContext.TraceIdentifier = correlationId ?? HttpContext.TraceIdentifier;
        Response.Headers["X-Correlation-ID"] = HttpContext.TraceIdentifier;

        var query = new HoldListQuery(accountId, status, transferId, limit, cursor);
        new HoldListQueryValidator().Validate(query).ThrowIfInvalid();
        return Ok(await holds.ListAsync(query, ct));
    }
}
