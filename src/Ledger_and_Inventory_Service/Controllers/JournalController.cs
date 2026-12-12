using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
[Microsoft.AspNetCore.Authorization.Authorize(Policy = Ledger_and_Inventory_Service.Security.ServicePermissions.Read)]
[Route("api/v1/journal-entries")]
public class JournalController(IJournalService journal) : ControllerBase
{
    [HttpGet("{entryId}")]
    [ProducesResponseType(typeof(JournalEntryResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    public async Task<IActionResult> Get(string entryId,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId, CancellationToken ct)
    {
        SetCorrelationId(correlationId);
        if (!Guid.TryParseExact(entryId, "D", out var parsed) || parsed == Guid.Empty)
            throw new AppException("ERROR_VALIDATION", 400, "entryId must be a non-empty UUID.");
        return Ok(await journal.GetAsync(parsed, ct));
    }

    [HttpGet]
    [ProducesResponseType(typeof(PagedJournalEntries), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    public async Task<IActionResult> List([FromQuery] string? from, [FromQuery] string? to,
        [FromQuery(Name = "entry_type")] string? entryType,
        [FromQuery(Name = "reference_id")] string? referenceId,
        [FromQuery(Name = "account_id")] string? accountId,
        [FromQuery] string? cursor,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct, [FromQuery] int limit = 50)
    {
        SetCorrelationId(correlationId);
        return Ok(await journal.ListAsync(new JournalQuery(from, to, entryType,
            referenceId, accountId, limit, cursor), ct));
    }

    private void SetCorrelationId(string? value)
    {
        if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > 64))
            throw new AppException("ERROR_VALIDATION", 400, "Invalid X-Correlation-ID");
        HttpContext.TraceIdentifier = value ?? HttpContext.TraceIdentifier;
        Response.Headers["X-Correlation-ID"] = HttpContext.TraceIdentifier;
    }
}
