using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Moderation;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Reports: any signed-in user flags a user, project, team, message, endorsement or showcase (<c>targetId</c> is the
/// project id for a showcase) for the admins. The reporter must be able to see the target (else 404). Reporting yourself
/// or your own content is 400; a second open report on the same target is 409. Nobody is notified when a report is made;
/// the reporter is notified when an admin closes it.
/// </summary>
[Route("api/v1/reports")]
[Authorize]
public sealed class ReportsController(ISender sender) : ApiController
{
    /// <summary>Reports something. Reason Other needs details.</summary>
    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.Reports)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(CreateReportRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CreateReportCommand(request.TargetType, request.TargetId, request.Reason, request.Details), cancellationToken),
            id => StatusCode(StatusCodes.Status201Created, new CreatedResponse(id)));

    /// <summary>The caller's own reports, newest first, every status unless filtered.</summary>
    [HttpGet("mine")]
    [ProducesResponseType<PagedResponse<MyReportResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] ReportStatus? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListMyReportsQuery(status, page, pageSize), cancellationToken), Ok);

    public sealed record CreateReportRequest(ReportTargetType TargetType, Guid TargetId, ReportReason Reason, string? Details);

    public sealed record CreatedResponse(Guid Id);
}
