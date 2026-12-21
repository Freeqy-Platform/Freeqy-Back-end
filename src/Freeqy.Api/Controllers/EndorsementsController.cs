using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Endorsements;
using Freeqy.Domain.Endorsements;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Endorsements: a project's Owner/Lead (with the owning team's Owner/Admins) or a supervisor vouches for a current or
/// former member's work on an Active or Completed project (text of 20-1000 characters, up to 3 catalog skills; one per
/// writer, member and project). The endorsed user accepts or declines it, and can hide an accepted one. Accepted ones show
/// on the public portfolio, except on private projects. Only the writer and the endorsed user see an endorsement here
/// (404 for anyone else). Outsiders writing on a project: public 403, private 404.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class EndorsementsController(ISender sender) : ApiController
{
    /// <summary>Endorses a member of the project. Starts Pending; the member is notified.</summary>
    [HttpPost("projects/{projectId:guid}/endorsements")]
    [EnableRateLimiting(RateLimitPolicies.Invitations)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Write(Guid projectId, WriteRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new WriteEndorsementCommand(projectId, request.EndorsedUserId, request.Text, request.SkillIds), cancellationToken),
            id => CreatedAtAction(nameof(Get), new { endorsementId = id }, new CreatedResponse(id)));

    /// <summary>Endorsements about the caller, newest first, every status unless filtered.</summary>
    [HttpGet("endorsements/received")]
    [ProducesResponseType<PagedResponse<EndorsementResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Received(
        [FromQuery] EndorsementStatus? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListReceivedEndorsementsQuery(status, page, pageSize), cancellationToken), Ok);

    /// <summary>Endorsements the caller wrote, newest first.</summary>
    [HttpGet("endorsements/written")]
    [ProducesResponseType<PagedResponse<EndorsementResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Written(
        [FromQuery] EndorsementStatus? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListWrittenEndorsementsQuery(status, page, pageSize), cancellationToken), Ok);

    [HttpGet("endorsements/{endorsementId:guid}")]
    [ProducesResponseType<EndorsementResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid endorsementId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetEndorsementQuery(endorsementId), cancellationToken), Ok);

    /// <summary>The writer edits it. It goes back to Pending and the member is notified again.</summary>
    [HttpPut("endorsements/{endorsementId:guid}")]
    [EnableRateLimiting(RateLimitPolicies.Invitations)]
    public async Task<IActionResult> Edit(Guid endorsementId, EditRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new EditEndorsementCommand(endorsementId, request.Text, request.SkillIds), cancellationToken), NoContent);

    /// <summary>The writer deletes it.</summary>
    [HttpDelete("endorsements/{endorsementId:guid}")]
    public async Task<IActionResult> Delete(Guid endorsementId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteEndorsementCommand(endorsementId), cancellationToken), NoContent);

    /// <summary>The endorsed user accepts a pending endorsement: it shows on their portfolio and the writer is notified.</summary>
    [HttpPost("endorsements/{endorsementId:guid}/accept")]
    public async Task<IActionResult> Accept(Guid endorsementId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AnswerEndorsementCommand(endorsementId, Accept: true), cancellationToken), NoContent);

    [HttpPost("endorsements/{endorsementId:guid}/decline")]
    public async Task<IActionResult> Decline(Guid endorsementId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AnswerEndorsementCommand(endorsementId, Accept: false), cancellationToken), NoContent);

    /// <summary>The endorsed user keeps an accepted endorsement off their portfolio.</summary>
    [HttpPut("endorsements/{endorsementId:guid}/hidden")]
    public async Task<IActionResult> Hide(Guid endorsementId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SetEndorsementHiddenCommand(endorsementId, Hidden: true), cancellationToken), NoContent);

    /// <summary>Shows a hidden endorsement on the portfolio again.</summary>
    [HttpDelete("endorsements/{endorsementId:guid}/hidden")]
    public async Task<IActionResult> Show(Guid endorsementId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SetEndorsementHiddenCommand(endorsementId, Hidden: false), cancellationToken), NoContent);

    public sealed record WriteRequest(Guid EndorsedUserId, string Text, IReadOnlyList<Guid>? SkillIds);

    public sealed record EditRequest(string Text, IReadOnlyList<Guid>? SkillIds);

    public sealed record CreatedResponse(Guid Id);
}
