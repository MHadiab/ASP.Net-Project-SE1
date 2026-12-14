using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
[Microsoft.AspNetCore.Authorization.Authorize(Policy = Ledger_and_Inventory_Service.Security.ServicePermissions.Post)]
public class PostingController(IPostingService posting, IdempotencyService idempotency) : ControllerBase
{
    [HttpPost("api/v1/entries")]
    [HttpPost("api/v1/journal-entries")]
    [ProducesResponseType(typeof(JournalEntryResponse), 201)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 409)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    public async Task<IActionResult> Post(PostJournalEntryRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? key,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId, CancellationToken ct)
    {
        correlationId ??= HttpContext.TraceIdentifier;
        HttpContext.TraceIdentifier = correlationId;
        Response.Headers["X-Correlation-ID"] = correlationId;
        var response = await idempotency.ExecuteAsync("post-journal", key, request, 201, async () =>
        {
            if (request.EntryType is not ("OPENING_BALANCE" or "ADJUSTMENT")
                || request.Lines is null || request.Lines.Any(line => line is null
                    || line.Direction is not ("DEBIT" or "CREDIT")))
                throw new AppException("ERROR_VALIDATION", 400, "Invalid direct posting request");
            var entry = await posting.PostAsync(new JournalEntry
            {
                EntryType = Enum.Parse<JournalEntryType>(request.EntryType),
                ReferenceType = request.ReferenceType, ReferenceId = request.ReferenceId,
                Description = request.Description, Currency = request.Currency,
                CorrelationId = correlationId, CreatedBy = "direct-posting",
                Lines = request.Lines.Select(line => new JournalLine
                {
                    AccountId = line.AccountId, Direction = Enum.Parse<JournalDirection>(line.Direction),
                    Amount = line.Amount
                }).ToList()
            }, ct);
            return new JournalEntryResponse(entry.Id, entry.EntryNumber, entry.EntryType.ToString(),
                entry.ReferenceType, entry.ReferenceId, entry.Description,
                new MoneyDto(entry.TotalAmount, entry.Currency), entry.PostedAt, entry.BusinessDate,
                null, false, entry.CorrelationId, entry.Lines.OrderBy(line => line.LineNo)
                    .Select(line => new JournalLineResponse(line.LineNo, line.AccountId,
                        line.Direction.ToString(), line.Amount, line.BalanceAfter)).ToArray());
        }, ct);
        return StatusCode(201, response);
    }
}
