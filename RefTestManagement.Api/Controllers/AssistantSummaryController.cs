using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Controllers;

/// <summary>Coarse counts only. There are deliberately no filters, totals, titles or participant fields.</summary>
[ApiController]
[Route("Account/AssistantSummary")]
[Authorize]
[Authorize(Policy = Permissions.Assistant.Use)]
[Authorize(Policy = Permissions.RefTests.ViewList)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AssistantSummaryController(IConfiguration configuration) : ControllerBase
{
    /// <summary>Returns no content until the operator explicitly enables staff drafting.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromServices] RefTestManagementContext context,
        CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("Assistant:Enabled"))
            return NoContent();

        // Multiple attempts by one mailbox must never satisfy the disclosure threshold.
        // Deduplicate and count in SQL. Lookup keys never leave the database.
        var groups = await context.RefTests
            .Where(test => !test.IsAnonymized && test.EmailLookupKey != null &&
                (test.Status == RefTestStatus.Pending || test.Status == RefTestStatus.InProgress ||
                 test.Status == RefTestStatus.Completed || test.Status == RefTestStatus.Expired))
            .Select(test => new { test.Status, test.EmailLookupKey })
            .Distinct()
            .GroupBy(test => test.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Status, row => row.Count, cancellationToken);

        // Independent, overlapping groups with no grand total or complementary breakdown.
        return Ok(new AssistantSummary(
            Band(groups.GetValueOrDefault(RefTestStatus.Pending)),
            Band(groups.GetValueOrDefault(RefTestStatus.InProgress)),
            Band(groups.GetValueOrDefault(RefTestStatus.Completed)),
            Band(groups.GetValueOrDefault(RefTestStatus.Expired))));
    }

    private static string? Band(int count) => count switch
    {
        < 5 => null,
        < 10 => "5–9",
        < 25 => "10–24",
        < 50 => "25–49",
        _ => "50+"
    };
}

/// <summary>Null covers absent and suppressed groups equally.</summary>
public sealed record AssistantSummary(string? Pending, string? InProgress, string? Completed, string? Expired);
