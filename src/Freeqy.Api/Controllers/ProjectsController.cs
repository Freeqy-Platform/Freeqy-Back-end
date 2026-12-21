using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Projects;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Projects, owned by a user or a team. Roles are Owner, Lead and Member; on a team project the team's
/// Owner and Admins act as Owner. Private projects answer 404 to anyone who can't see them.
/// </summary>
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectsController(ISender sender) : ApiController
{
    /// <summary>Projects the caller can see, or with mine=true the ones they are in or manage through a team.</summary>
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PagedResponse<ProjectSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] ListProjectsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    [HttpGet("{projectId:guid}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<ProjectDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetProjectQuery(projectId), cancellationToken), Ok);

    /// <summary>Creates a project owned by the caller, or by a team they manage when teamId is set.</summary>
    [HttpPost]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(CreateProjectCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken),
            id => CreatedAtAction(nameof(Get), new { projectId = id }, new CreatedResponse(id)));

    [HttpPut("{projectId:guid}")]
    public async Task<IActionResult> Update(Guid projectId, ProjectDetailsRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateProjectCommand(
            projectId, request.Name, request.Description, request.Visibility, request.CategoryId,
            request.TechnologyIds, request.StartDate, request.EndDate, request.Type), cancellationToken), NoContent);

    [HttpPut("{projectId:guid}/status")]
    public async Task<IActionResult> ChangeStatus(Guid projectId, StatusRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ChangeProjectStatusCommand(projectId, request.Status), cancellationToken), NoContent);

    [HttpDelete("{projectId:guid}")]
    public async Task<IActionResult> Delete(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteProjectCommand(projectId), cancellationToken), NoContent);

    /// <summary>Moves a project the caller owns to a team where they are Owner or Admin. They stay on as Lead.</summary>
    [HttpPost("{projectId:guid}/move-to-team")]
    public async Task<IActionResult> MoveToTeam(Guid projectId, MoveRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new MoveProjectToTeamCommand(projectId, request.TeamId), cancellationToken), NoContent);

    // ---------- Members ----------

    [HttpPut("{projectId:guid}/members/{userId:guid}/role")]
    public async Task<IActionResult> ChangeRole(Guid projectId, Guid userId, RoleRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ChangeProjectMemberRoleCommand(projectId, userId, request.Role), cancellationToken), NoContent);

    [HttpDelete("{projectId:guid}/members/{userId:guid}")]
    public async Task<IActionResult> RemoveMember(Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveProjectMemberCommand(projectId, userId), cancellationToken), NoContent);

    [HttpPost("{projectId:guid}/leave")]
    public async Task<IActionResult> Leave(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new LeaveProjectCommand(projectId), cancellationToken), NoContent);

    // ---------- Invitations (project side) ----------

    [HttpGet("{projectId:guid}/invitations")]
    [ProducesResponseType<IReadOnlyList<ProjectInvitationResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ProjectInvitations(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListProjectInvitationsQuery(projectId), cancellationToken), Ok);

    [HttpPost("{projectId:guid}/invitations")]
    [EnableRateLimiting(RateLimitPolicies.Invitations)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Invite(Guid projectId, InviteRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new InviteToProjectCommand(projectId, request.UserId, request.Role ?? ProjectRole.Member), cancellationToken),
            id => StatusCode(StatusCodes.Status201Created, new CreatedResponse(id)));

    [HttpDelete("{projectId:guid}/invitations/{invitationId:guid}")]
    public async Task<IActionResult> CancelInvitation(Guid projectId, Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CancelProjectInvitationCommand(projectId, invitationId), cancellationToken), NoContent);

    // ---------- Invitations (invitee side) ----------

    [HttpGet("invitations/mine")]
    [ProducesResponseType<IReadOnlyList<ProjectInvitationResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyInvitations(CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMyProjectInvitationsQuery(), cancellationToken), Ok);

    /// <summary>Joins the project. Returns its id.</summary>
    [HttpPost("invitations/{invitationId:guid}/accept")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Accept(Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AcceptProjectInvitationCommand(invitationId), cancellationToken), id => Ok(new CreatedResponse(id)));

    [HttpPost("invitations/{invitationId:guid}/decline")]
    public async Task<IActionResult> Decline(Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeclineProjectInvitationCommand(invitationId), cancellationToken), NoContent);

    public sealed record CreatedResponse(Guid Id);

    public sealed record ProjectDetailsRequest(
        string Name,
        string? Description,
        ProjectVisibility Visibility,
        Guid CategoryId,
        IReadOnlyCollection<Guid>? TechnologyIds,
        DateOnly? StartDate,
        DateOnly? EndDate,
        ProjectType? Type = null);

    public sealed record StatusRequest(ProjectStatus Status);

    public sealed record MoveRequest(Guid TeamId);

    public sealed record RoleRequest(ProjectRole Role);

    public sealed record InviteRequest(Guid UserId, ProjectRole? Role);
}
