using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Teams;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Teams: lasting groups that can own projects. Roles are Owner, Admin and Member.
/// Private teams answer 404 to anyone who isn't a member.
/// </summary>
[Route("api/v1/teams")]
[Authorize]
public sealed class TeamsController(ISender sender) : ApiController
{
    /// <summary>Public teams, or with mine=true every team the caller belongs to.</summary>
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PagedResponse<TeamSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] ListTeamsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    [HttpGet("{teamId:guid}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<TeamDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid teamId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetTeamQuery(teamId), cancellationToken), Ok);

    [HttpPost]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(CreateTeamCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken),
            id => CreatedAtAction(nameof(Get), new { teamId = id }, new CreatedResponse(id)));

    [HttpPut("{teamId:guid}")]
    public async Task<IActionResult> Update(Guid teamId, TeamDetailsRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateTeamCommand(teamId, request.Name, request.Description, request.Visibility), cancellationToken), NoContent);

    [HttpDelete("{teamId:guid}")]
    public async Task<IActionResult> Delete(Guid teamId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteTeamCommand(teamId), cancellationToken), NoContent);

    // ---------- Members ----------

    [HttpPut("{teamId:guid}/members/{userId:guid}/role")]
    public async Task<IActionResult> ChangeRole(Guid teamId, Guid userId, RoleRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ChangeTeamMemberRoleCommand(teamId, userId, request.Role), cancellationToken), NoContent);

    [HttpDelete("{teamId:guid}/members/{userId:guid}")]
    public async Task<IActionResult> RemoveMember(Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveTeamMemberCommand(teamId, userId), cancellationToken), NoContent);

    [HttpPost("{teamId:guid}/leave")]
    public async Task<IActionResult> Leave(Guid teamId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new LeaveTeamCommand(teamId), cancellationToken), NoContent);

    /// <summary>Hands the team to another member; the current owner becomes Admin.</summary>
    [HttpPost("{teamId:guid}/transfer-ownership")]
    public async Task<IActionResult> TransferOwnership(Guid teamId, TransferRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new TransferTeamOwnershipCommand(teamId, request.NewOwnerId), cancellationToken), NoContent);

    // ---------- Invitations (team side) ----------

    [HttpGet("{teamId:guid}/invitations")]
    [ProducesResponseType<IReadOnlyList<TeamInvitationResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TeamInvitations(Guid teamId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListTeamInvitationsQuery(teamId), cancellationToken), Ok);

    [HttpPost("{teamId:guid}/invitations")]
    [EnableRateLimiting(RateLimitPolicies.Invitations)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Invite(Guid teamId, InviteRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new InviteToTeamCommand(teamId, request.UserId, request.Role ?? TeamRole.Member), cancellationToken),
            id => StatusCode(StatusCodes.Status201Created, new CreatedResponse(id)));

    [HttpDelete("{teamId:guid}/invitations/{invitationId:guid}")]
    public async Task<IActionResult> CancelInvitation(Guid teamId, Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CancelTeamInvitationCommand(teamId, invitationId), cancellationToken), NoContent);

    // ---------- Invitations (invitee side) ----------

    [HttpGet("invitations/mine")]
    [ProducesResponseType<IReadOnlyList<TeamInvitationResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyInvitations(CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMyTeamInvitationsQuery(), cancellationToken), Ok);

    /// <summary>Joins the team. Returns its id.</summary>
    [HttpPost("invitations/{invitationId:guid}/accept")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Accept(Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AcceptTeamInvitationCommand(invitationId), cancellationToken), teamId => Ok(new CreatedResponse(teamId)));

    [HttpPost("invitations/{invitationId:guid}/decline")]
    public async Task<IActionResult> Decline(Guid invitationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeclineTeamInvitationCommand(invitationId), cancellationToken), NoContent);

    public sealed record CreatedResponse(Guid Id);

    public sealed record TeamDetailsRequest(string Name, string? Description, TeamVisibility Visibility);

    public sealed record RoleRequest(TeamRole Role);

    public sealed record TransferRequest(Guid NewOwnerId);

    public sealed record InviteRequest(Guid UserId, TeamRole? Role);
}
