using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Catalog;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// The admin-managed lists: <c>tracks</c>, <c>skills</c>, <c>technologies</c> and <c>categories</c>.
/// Anyone can read them; only admins change them. Users can suggest skills.
/// </summary>
[Route("api/v1/catalog")]
public sealed class CatalogController(ISender sender) : ApiController
{
    /// <summary>Lists one catalog. Admins can pass includeInactive and skillStatus (e.g. Pending to review suggestions).</summary>
    [HttpGet("{kind}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PagedResponse<CatalogItemResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        string kind,
        [FromQuery] string? search,
        [FromQuery] bool includeInactive = false,
        [FromQuery] SkillStatus? skillStatus = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (ParseKind(kind) is not { } catalog)
            return NotFound();

        var query = new ListCatalogItemsQuery(catalog, search, includeInactive, skillStatus, page, pageSize);
        return Match(await sender.Send(query, cancellationToken), Ok);
    }

    [HttpPost("{kind}")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType<CatalogItemResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(string kind, NameRequest request, CancellationToken cancellationToken)
    {
        if (ParseKind(kind) is not { } catalog)
            return NotFound();

        return Match(await sender.Send(new CreateCatalogItemCommand(catalog, request.Name), cancellationToken),
            item => StatusCode(StatusCodes.Status201Created, item));
    }

    /// <summary>Renames an item and/or (de)activates it. Items are never deleted.</summary>
    [HttpPut("{kind}/{id:guid}")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType<CatalogItemResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string kind, Guid id, UpdateRequest request, CancellationToken cancellationToken)
    {
        if (ParseKind(kind) is not { } catalog)
            return NotFound();

        return Match(await sender.Send(new UpdateCatalogItemCommand(catalog, id, request.Name, request.IsActive), cancellationToken), Ok);
    }

    /// <summary>
    /// Suggests a missing skill. Returns the existing skill if one has that name already.
    /// The returned id can be added to the profile right away; it shows publicly once an admin approves it.
    /// </summary>
    [HttpPost("skills/suggestions")]
    [Authorize]
    [ProducesResponseType<CatalogItemResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SuggestSkill(NameRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SuggestSkillCommand(request.Name), cancellationToken), Ok);

    [HttpPost("skills/{id:guid}/approve")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType<CatalogItemResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ApproveSkill(Guid id, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ApproveSkillCommand(id), cancellationToken), Ok);

    /// <summary>Deletes a pending suggestion and removes it from every profile.</summary>
    [HttpPost("skills/{id:guid}/reject")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> RejectSkill(Guid id, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RejectSkillCommand(id), cancellationToken), NoContent);

    /// <summary>Moves every profile from this skill to the target skill, then deletes this one.</summary>
    [HttpPost("skills/{id:guid}/merge")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType<CatalogItemResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MergeSkill(Guid id, MergeRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new MergeSkillCommand(id, request.TargetSkillId), cancellationToken), Ok);

    public sealed record NameRequest(string Name);

    public sealed record UpdateRequest(string Name, bool IsActive);

    public sealed record MergeRequest(Guid TargetSkillId);

    private static CatalogKind? ParseKind(string kind) => kind.ToLowerInvariant() switch
    {
        "tracks" => CatalogKind.Tracks,
        "skills" => CatalogKind.Skills,
        "technologies" => CatalogKind.Technologies,
        "categories" => CatalogKind.Categories,
        _ => null
    };
}
