using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Openings;
using Freeqy.Domain.Openings;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Openings (roles a project or a team wants to fill) and the join requests users send to them. Managers (project
/// Owner/Lead, team Owner/Admin) create, edit, close and reopen openings and answer requests. Anyone who can see the
/// project or team applies. Private projects/teams return 404 to outsiders; managing routes return 403 to the rest.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class OpeningsController(ISender sender) : ApiController
{
    // ---------- Project and team openings ----------

    /// <summary>By default the openings taking requests; includeClosed=true adds filled, closed and expired ones.</summary>
    [HttpGet("projects/{projectId:guid}/openings")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PagedResponse<OpeningSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ProjectOpenings(Guid projectId, [FromQuery] HostListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(projectId, null), cancellationToken), Ok);

    [HttpPost("projects/{projectId:guid}/openings")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateForProject(Guid projectId, OpeningRequest request, CancellationToken cancellationToken) =>
        Created(await sender.Send(request.ToCreate(projectId, null), cancellationToken));

    [HttpGet("teams/{teamId:guid}/openings")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PagedResponse<OpeningSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TeamOpenings(Guid teamId, [FromQuery] HostListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(null, teamId), cancellationToken), Ok);

    [HttpPost("teams/{teamId:guid}/openings")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateForTeam(Guid teamId, OpeningRequest request, CancellationToken cancellationToken) =>
        Created(await sender.Send(request.ToCreate(null, teamId), cancellationToken));

    // ---------- Openings ----------

    /// <summary>Openings taking requests across public projects and teams. Filters: search, skillIds, hostType, categoryId, university, sort.</summary>
    [HttpGet("openings")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PagedResponse<OpeningSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Browse([FromQuery] BrowseOpeningsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    [HttpGet("openings/{openingId:guid}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<OpeningDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid openingId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetOpeningQuery(openingId), cancellationToken), Ok);

    /// <summary>Replaces the details. Seats can't go below the filled ones.</summary>
    [HttpPut("openings/{openingId:guid}")]
    public async Task<IActionResult> Update(Guid openingId, OpeningRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateOpeningCommand(
            openingId, request.Title, request.Description, request.Seats, request.SkillIds ?? [], request.ClosesAt), cancellationToken), NoContent);

    /// <summary>Pending requests are rejected and their applicants notified.</summary>
    [HttpPost("openings/{openingId:guid}/close")]
    public async Task<IActionResult> Close(Guid openingId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CloseOpeningCommand(openingId), cancellationToken), NoContent);

    [HttpPost("openings/{openingId:guid}/reopen")]
    public async Task<IActionResult> Reopen(Guid openingId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ReopenOpeningCommand(openingId), cancellationToken), NoContent);

    // ---------- Join requests ----------

    /// <summary>Apply with an optional message.</summary>
    [HttpPost("openings/{openingId:guid}/requests")]
    [EnableRateLimiting(RateLimitPolicies.Invitations)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Apply(Guid openingId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ApplyRequest? request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ApplyToOpeningCommand(openingId, request?.Message), cancellationToken),
            id => StatusCode(StatusCodes.Status201Created, new CreatedResponse(id)));

    /// <summary>Managers only. Pending ones by default; status picks another.</summary>
    [HttpGet("openings/{openingId:guid}/requests")]
    [ProducesResponseType<PagedResponse<JoinRequestResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Requests(Guid openingId, [FromQuery] RequestListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListJoinRequestsQuery(openingId, request.Status ?? JoinRequestStatus.Pending, request.Page, request.PageSize),
            cancellationToken), Ok);

    /// <summary>The caller's requests, newest first.</summary>
    [HttpGet("openings/requests/mine")]
    [ProducesResponseType<PagedResponse<JoinRequestResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyRequests([FromQuery] RequestListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMyJoinRequestsQuery(request.Status, request.Page, request.PageSize), cancellationToken), Ok);

    /// <summary>The applicant joins as Member.</summary>
    [HttpPost("openings/requests/{requestId:guid}/accept")]
    public async Task<IActionResult> Accept(Guid requestId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AcceptJoinRequestCommand(requestId), cancellationToken), NoContent);

    /// <summary>Optional reason, shown to the applicant.</summary>
    [HttpPost("openings/requests/{requestId:guid}/reject")]
    public async Task<IActionResult> Reject(Guid requestId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RejectRequest? request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RejectJoinRequestCommand(requestId, request?.Reason), cancellationToken), NoContent);

    /// <summary>The applicant takes back their pending request.</summary>
    [HttpPost("openings/requests/{requestId:guid}/withdraw")]
    public async Task<IActionResult> Withdraw(Guid requestId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new WithdrawJoinRequestCommand(requestId), cancellationToken), NoContent);

    private IActionResult Created(Domain.Common.Result<Guid> result) =>
        Match(result, id => CreatedAtAction(nameof(Get), new { openingId = id }, new CreatedResponse(id)));

    public sealed record CreatedResponse(Guid Id);

    /// <summary>closesAt (optional) takes an offset or UTC (Z); it is stored in UTC.</summary>
    public sealed record OpeningRequest(
        string Title,
        string? Description,
        int Seats,
        IReadOnlyCollection<Guid>? SkillIds,
        DateTimeOffset? ClosesAt)
    {
        public CreateOpeningCommand ToCreate(Guid? projectId, Guid? teamId) =>
            new(projectId, teamId, Title, Description, Seats, SkillIds ?? [], ClosesAt);
    }

    public sealed record HostListRequest(bool IncludeClosed = false, int Page = 1, int PageSize = Paging.DefaultPageSize)
    {
        public ListOpeningsQuery ToQuery(Guid? projectId, Guid? teamId) => new(projectId, teamId, IncludeClosed, Page, PageSize);
    }

    public sealed record RequestListRequest(JoinRequestStatus? Status = null, int Page = 1, int PageSize = Paging.DefaultPageSize);

    public sealed record ApplyRequest(string? Message);

    public sealed record RejectRequest(string? Reason);
}
