using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Discovery;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Skill- and campus-based matching (no AI): recommended projects and openings for the signed-in user, and suggested
/// candidate members for managers of an opening, project or team.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class DiscoveryController(ISender sender) : ApiController
{
    /// <summary>Public Planning/Active projects whose open openings match the caller's approved skills.</summary>
    [HttpGet("discovery/projects")]
    [ProducesResponseType<PagedResponse<RecommendedProjectResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RecommendedProjects([FromQuery] RecommendProjectsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    /// <summary>Openings taking requests across public projects and teams that match the caller's approved skills.</summary>
    [HttpGet("discovery/openings")]
    [ProducesResponseType<PagedResponse<RecommendedOpeningResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RecommendedOpenings([FromQuery] RecommendOpeningsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    /// <summary>Managers only. Candidate members matching the opening's required skills.</summary>
    [HttpGet("openings/{openingId:guid}/suggested-members")]
    [ProducesResponseType<PagedResponse<SuggestedMemberResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SuggestedForOpening(
        Guid openingId, [FromQuery] SuggestMembersRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(openingId, null, null), cancellationToken), Ok);

    /// <summary>Managers only. Candidate members matching the skills of the project's openings taking requests.</summary>
    [HttpGet("projects/{projectId:guid}/suggested-members")]
    [ProducesResponseType<PagedResponse<SuggestedMemberResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SuggestedForProject(
        Guid projectId, [FromQuery] SuggestMembersRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(null, projectId, null), cancellationToken), Ok);

    /// <summary>Managers only. Candidate members matching the skills of the team's openings taking requests.</summary>
    [HttpGet("teams/{teamId:guid}/suggested-members")]
    [ProducesResponseType<PagedResponse<SuggestedMemberResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SuggestedForTeam(
        Guid teamId, [FromQuery] SuggestMembersRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(null, null, teamId), cancellationToken), Ok);

    public sealed record SuggestMembersRequest(
        bool SameUniversity = false,
        bool SameFaculty = false,
        string? University = null,
        string? Faculty = null,
        UserAvailability? Availability = null,
        int Page = 1,
        int PageSize = Paging.DefaultPageSize)
    {
        public SuggestMembersQuery ToQuery(Guid? openingId, Guid? projectId, Guid? teamId) =>
            new(openingId, projectId, teamId, SameUniversity, SameFaculty, University, Faculty, Availability, Page, PageSize);
    }
}
