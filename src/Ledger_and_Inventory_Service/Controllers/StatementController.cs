using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
// using Ledger_and_Inventory_Service.Security;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Ledger_and_Inventory_Service.Validators;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
// [Authorize(Policy = ServicePermissions.Read)]
[Route("api/v1/ledger-accounts/{accountId:guid}/statement")]
public class StatementController(IStatementService statements) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(StatementResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    public async Task<IActionResult> Get(Guid accountId,
        [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? cursor,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct, [FromQuery] int limit = 50)
    {
        if (correlationId is not null && (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 64))
            throw new AppException("ERROR_VALIDATION", 400, "Invalid X-Correlation-ID");
        HttpContext.TraceIdentifier = correlationId ?? HttpContext.TraceIdentifier;
        Response.Headers["X-Correlation-ID"] = HttpContext.TraceIdentifier;

        var query = new StatementQuery(from, to, limit, cursor);
        new StatementQueryValidator().Validate(query).ThrowIfInvalid();
        return Ok(await statements.GetAsync(accountId, query, ct));
    }
}