using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

// Read-only. Account creation and status changes come from S1 through AccountsController.
[ApiController]
[Route("api/v1/ledger-accounts")]
public class LedgerAccountsController(
    ILedgerAccountService accountService,
    IBalanceService balanceService) : ControllerBase
{
    [HttpGet("{accountId:guid}")]
    [ProducesResponseType(typeof(LedgerAccountResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    public async Task<IActionResult> Get(
        Guid accountId,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct)
    {
        UseCorrelationId(correlationId);
        return Ok(await accountService.GetAsync(accountId, ct));
    }

    [HttpGet("{accountId:guid}/balance")]
    [ProducesResponseType(typeof(BalanceResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    public async Task<IActionResult> GetBalance(
        Guid accountId,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct)
    {
        UseCorrelationId(correlationId);
        return Ok(await balanceService.GetBalanceAsync(accountId, ct));
    }

    private void UseCorrelationId(string? correlationId)
    {
        var id = string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 64
            ? HttpContext.TraceIdentifier
            : correlationId;

        HttpContext.TraceIdentifier = id;

        Response.OnStarting(() =>
        {
            Response.Headers["X-Correlation-ID"] = id;
            return Task.CompletedTask;
        });
    }
}