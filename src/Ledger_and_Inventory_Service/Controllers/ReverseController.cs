using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Security;
using Ledger_and_Inventory_Service.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
[Authorize(Policy = ServicePermissions.Reverse)]
public class ReverseController(ReverseService reverse, IdempotencyService idempotency,
    ReversalApprovalService approval) : ControllerBase
{
    [HttpPost("api/v1/journal-entries/{entryId}/reverse")]
    public async Task<IActionResult> Reverse(string entryId, ReverseEntryRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        if (!Guid.TryParseExact(entryId, "D", out var parsed) || parsed == Guid.Empty)
            throw new AppException("ERROR_VALIDATION", 400, "entryId must be a non-empty UUID");
        var response = await approval.WithEntryLockAsync(parsed, async () =>
        {
            await approval.PrepareAsync(parsed, request, key,
                User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "authentication-disabled", HttpContext.TraceIdentifier, ct);
            var idempotencyRequest = new { entryId = parsed, request };
            var replay = await idempotency.GetReplayAsync<object, JournalEntryResponse>("reverse-journal", key!, idempotencyRequest, ct);
            if (replay is not null) return replay;
            var evidence = await approval.ConsumeAsync(parsed, request, key!, HttpContext.TraceIdentifier, ct);
            return await idempotency.ExecuteAsync("reverse-journal", key, idempotencyRequest, 201,
                async () =>
                {
                    var reversal = await reverse.ReverseAsync(parsed, request, HttpContext.TraceIdentifier, ct);
                    await approval.CompleteAsync(key!, reversal.EntryId, evidence, ct);
                    return reversal;
                }, ct);
        }, ct);
        return StatusCode(201, response);
    }

    [HttpGet("api/v1/reversal-approvals/pending")]
    public async Task<IActionResult> Pending([FromQuery] int offset = 0, CancellationToken ct = default)
    {
        if (offset < 0) throw new AppException("ERROR_VALIDATION", 400, "offset must be non-negative");
        return Ok(await approval.GetPendingAsync(ct, offset));
    }
}
