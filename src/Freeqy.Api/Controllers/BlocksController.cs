using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Moderation;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Blocking between users. The effect is mutual (no DMs, invitations, endorsements or join requests between them, and
/// they don't find each other), but only the blocker sees the block and can lift it; the blocked user isn't told. Making a
/// block cancels what was pending between them. Up to 500 blocks per user.
/// </summary>
[Route("api/v1/users/me/blocks")]
[Authorize]
public sealed class BlocksController(ISender sender) : ApiController
{
    /// <summary>Users the caller blocked, newest first. No email or phone.</summary>
    [HttpGet]
    [ProducesResponseType<PagedResponse<BlockedUserResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Match(await sender.Send(new ListBlockedUsersQuery(page, pageSize), cancellationToken), Ok);

    /// <summary>Blocks a user. Idempotent. Self 400, unknown 404, more than 500 blocks 409.</summary>
    [HttpPut("{userId:guid}")]
    public async Task<IActionResult> Block(Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new BlockMemberCommand(userId), cancellationToken), NoContent);

    /// <summary>Lifts a block. Idempotent.</summary>
    [HttpDelete("{userId:guid}")]
    public async Task<IActionResult> Unblock(Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UnblockMemberCommand(userId), cancellationToken), NoContent);
}
