using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Admin;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Admin dashboard: platform stats, user management (emails and phone numbers are shown here only) and the reports queue.
/// Resolving or dismissing a report closes every open report on the same target. Blocking and unblocking accounts stay on
/// the users routes. Admins only (403 for everyone else).
/// </summary>
[Route("api/v1/admin")]
[Authorize(Roles = Roles.Admin)]
public sealed class AdminController(ISender sender) : ApiController
{
    // ---------- Stats ----------

    [HttpGet("stats")]
    [ProducesResponseType<AdminStatsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Stats(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetAdminStatsQuery(), cancellationToken), Ok);

    // ---------- Users ----------

    /// <summary>Accounts, newest first. Search by name, username or email; filter by blocked, confirmed and role.</summary>
    [HttpGet("users")]
    [ProducesResponseType<PagedResponse<AdminUserResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListUsers(
        [FromQuery] string? search,
        [FromQuery] bool? blocked,
        [FromQuery] bool? confirmed,
        [FromQuery] string? role,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListAdminUsersQuery(search, blocked, confirmed, role, page, pageSize), cancellationToken), Ok);

    [HttpGet("users/{userId:guid}")]
    [ProducesResponseType<AdminUserDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUser(Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetAdminUserQuery(userId), cancellationToken), Ok);

    // ---------- Reports ----------

    /// <summary>The queue, grouped by target. Default status: open (Open and InReview).</summary>
    [HttpGet("reports")]
    [ProducesResponseType<PagedResponse<AdminReportGroupResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListReports(
        [FromQuery] ReportStatus? status,
        [FromQuery] ReportTargetType? targetType,
        [FromQuery] ReportReason? reason,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListAdminReportsQuery(status, targetType, reason, page, pageSize), cancellationToken), Ok);

    [HttpGet("reports/{reportId:guid}")]
    [ProducesResponseType<AdminReportDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReport(Guid reportId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetAdminReportQuery(reportId), cancellationToken), Ok);

    [HttpPost("reports/{reportId:guid}/review")]
    public async Task<IActionResult> Review(Guid reportId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new StartReportReviewCommand(reportId), cancellationToken), NoContent);

    /// <summary>Applies the action and resolves every open report on the same target.</summary>
    [HttpPost("reports/{reportId:guid}/resolve")]
    public async Task<IActionResult> Resolve(Guid reportId, ResolveRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ResolveReportCommand(reportId, request.Action, request.Note), cancellationToken), NoContent);

    /// <summary>Dismisses every open report on the same target.</summary>
    [HttpPost("reports/{reportId:guid}/dismiss")]
    public async Task<IActionResult> Dismiss(Guid reportId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DismissRequest? request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DismissReportCommand(reportId, request?.Note), cancellationToken), NoContent);

    // ---------- Suspensions ----------

    [HttpPost("projects/{projectId:guid}/unsuspend")]
    public async Task<IActionResult> UnsuspendProject(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UnsuspendProjectCommand(projectId), cancellationToken), NoContent);

    [HttpPost("teams/{teamId:guid}/unsuspend")]
    public async Task<IActionResult> UnsuspendTeam(Guid teamId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UnsuspendTeamCommand(teamId), cancellationToken), NoContent);

    /// <summary>Lifts a showcase takedown so the project's managers can publish it again.</summary>
    [HttpPost("projects/{projectId:guid}/showcase/restore")]
    public async Task<IActionResult> RestoreShowcase(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RestoreShowcaseCommand(projectId), cancellationToken), NoContent);

    public sealed record ResolveRequest(ReportAction Action, string? Note);

    public sealed record DismissRequest(string? Note);
}
