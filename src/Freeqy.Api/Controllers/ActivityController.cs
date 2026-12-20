using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Activities;
using Freeqy.Domain.Activities;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// The activity log: what happened in a project (tasks, members and supervisors, milestones, the project itself,
/// resources, meetings), newest first. Only members and supervisors read a project's log: outsiders get 403 for public
/// projects and 404 for private ones. New entries are also pushed as <c>ActivityAdded</c> on <c>/hubs/board</c>.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class ActivityController(ISender sender) : ApiController
{
    /// <summary>A project's activity. Filters: <c>category</c> and <c>actorId</c>.</summary>
    [HttpGet("projects/{projectId:guid}/activity")]
    [ProducesResponseType<PagedResponse<ActivityEntryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ForProject(
        Guid projectId,
        [FromQuery] ActivityCategory? category,
        [FromQuery] Guid? actorId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListProjectActivityQuery(projectId, category, actorId, page, pageSize), cancellationToken), Ok);

    /// <summary>The caller's feed across the projects they are in or supervise. Filters: <c>projectId</c> and <c>category</c>.</summary>
    [HttpGet("activity/mine")]
    [ProducesResponseType<PagedResponse<ActivityEntryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] Guid? projectId,
        [FromQuery] ActivityCategory? category,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListMyActivityQuery(projectId, category, page, pageSize), cancellationToken), Ok);
}
