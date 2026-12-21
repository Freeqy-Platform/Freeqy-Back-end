using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Milestones;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Milestones;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// A project's milestones and supervisors. Managers (Owner/Lead) create, edit, start, submit, reopen and delete
/// milestones; supervisors and managers approve them or request changes; members and supervisors read and comment.
/// Supervisors are invited by email (an account isn't needed yet) and read everything in the project, even when it's
/// private, but change nothing else. Archived and Completed projects are read-only (409). Outsiders get 403 for public
/// projects and 404 for private ones.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class MilestonesController(ISender sender) : ApiController
{
    // ---------- Milestones ----------

    /// <summary>In order, with the count of linked tasks and of those Done.</summary>
    [HttpGet("projects/{projectId:guid}/milestones")]
    [ProducesResponseType<IReadOnlyList<MilestoneResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMilestonesQuery(projectId), cancellationToken), Ok);

    [HttpGet("milestones/{milestoneId:guid}")]
    [ProducesResponseType<MilestoneResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid milestoneId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetMilestoneQuery(milestoneId), cancellationToken), Ok);

    /// <summary>Managers only; up to 30 per project and 10 deliverable links each.</summary>
    [HttpPost("projects/{projectId:guid}/milestones")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(Guid projectId, MilestoneRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CreateMilestoneCommand(projectId, request.Title, request.Description, request.DueDate, request.Deliverables), cancellationToken),
            id => CreatedAtAction(nameof(Get), new { milestoneId = id }, new CreatedResponse(id)));

    /// <summary>Managers only. deliverables null keeps the current links; an empty list clears them.</summary>
    [HttpPut("milestones/{milestoneId:guid}")]
    public async Task<IActionResult> Update(Guid milestoneId, MilestoneRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateMilestoneCommand(milestoneId, request.Title, request.Description, request.DueDate, request.Deliverables), cancellationToken), NoContent);

    /// <summary>Managers only. Linked tasks stay, unlinked.</summary>
    [HttpDelete("milestones/{milestoneId:guid}")]
    public async Task<IActionResult> Delete(Guid milestoneId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteMilestoneCommand(milestoneId), cancellationToken), NoContent);

    /// <summary>Managers: Start (Planned → InProgress), Submit (for review; notifies the supervisors) or Reopen.</summary>
    [HttpPost("milestones/{milestoneId:guid}/status")]
    public async Task<IActionResult> ChangeStatus(Guid milestoneId, StatusRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ChangeMilestoneStatusCommand(milestoneId, request.Action), cancellationToken), NoContent);

    /// <summary>Supervisors and managers approve a submitted milestone, or request changes (comment required).</summary>
    [HttpPost("milestones/{milestoneId:guid}/review")]
    public async Task<IActionResult> Review(Guid milestoneId, ReviewRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ReviewMilestoneCommand(milestoneId, request.Approve, request.Comment), cancellationToken), NoContent);

    // ---------- Comments ----------

    [HttpGet("milestones/{milestoneId:guid}/comments")]
    [ProducesResponseType<PagedResponse<MilestoneCommentResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Comments(
        Guid milestoneId, [FromQuery] int page = 1, [FromQuery] int pageSize = Paging.DefaultPageSize, CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListMilestoneCommentsQuery(milestoneId, page, pageSize), cancellationToken), Ok);

    [HttpPost("milestones/{milestoneId:guid}/comments")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> PostComment(Guid milestoneId, CommentRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new PostMilestoneCommentCommand(milestoneId, request.Content), cancellationToken),
            id => CreatedAtAction(nameof(Comments), new { milestoneId }, new CreatedResponse(id)));

    /// <summary>The author or a project manager.</summary>
    [HttpDelete("milestones/{milestoneId:guid}/comments/{commentId:guid}")]
    public async Task<IActionResult> DeleteComment(Guid milestoneId, Guid commentId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteMilestoneCommentCommand(milestoneId, commentId), cancellationToken), NoContent);

    // ---------- Supervisors (project side) ----------

    /// <summary>Anyone who can see the project; managers also get the pending invitations.</summary>
    [HttpGet("projects/{projectId:guid}/supervisors")]
    [ProducesResponseType<ProjectSupervisorsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Supervisors(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListProjectSupervisorsQuery(projectId), cancellationToken), Ok);

    /// <summary>Managers invite an email (registered or not). At most 2 supervisors, pending invitations included.</summary>
    [HttpPost("projects/{projectId:guid}/supervisors/invitations")]
    [EnableRateLimiting(RateLimitPolicies.Invitations)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> InviteSupervisor(Guid projectId, InviteSupervisorRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new InviteSupervisorCommand(projectId, request.Email), cancellationToken),
            id => CreatedAtAction(nameof(Supervisors), new { projectId }, new CreatedResponse(id)));

    [HttpDelete("projects/{projectId:guid}/supervisors/invitations/{invitationId:guid}")]
    public async Task<IActionResult> CancelSupervisorInvitation(Guid projectId, Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CancelSupervisorInvitationCommand(projectId, invitationId), cancellationToken), NoContent);

    /// <summary>Managers remove a supervisor; supervisors pass their own id to leave.</summary>
    [HttpDelete("projects/{projectId:guid}/supervisors/{userId:guid}")]
    public async Task<IActionResult> RemoveSupervisor(Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveSupervisorCommand(projectId, userId), cancellationToken), NoContent);

    // ---------- Supervisor invitations (invitee side) ----------

    /// <summary>Pending invitations sent to the caller's confirmed email.</summary>
    [HttpGet("supervisor-invitations/mine")]
    [ProducesResponseType<IReadOnlyList<SupervisorInvitationResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MySupervisorInvitations(CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMySupervisorInvitationsQuery(), cancellationToken), Ok);

    /// <summary>The caller's confirmed email must be the invited one.</summary>
    [HttpPost("supervisor-invitations/{invitationId:guid}/accept")]
    public async Task<IActionResult> AcceptSupervisorInvitation(Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AcceptSupervisorInvitationCommand(invitationId), cancellationToken), NoContent);

    [HttpPost("supervisor-invitations/{invitationId:guid}/decline")]
    public async Task<IActionResult> DeclineSupervisorInvitation(Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeclineSupervisorInvitationCommand(invitationId), cancellationToken), NoContent);

    public sealed record MilestoneRequest(string Title, string? Description, DateOnly? DueDate, IReadOnlyList<MilestoneDeliverableInput>? Deliverables = null);

    public sealed record StatusRequest(MilestoneAction Action);

    public sealed record ReviewRequest(bool Approve, string? Comment = null);

    public sealed record CommentRequest(string Content);

    public sealed record InviteSupervisorRequest(string Email);

    public sealed record CreatedResponse(Guid Id);
}
