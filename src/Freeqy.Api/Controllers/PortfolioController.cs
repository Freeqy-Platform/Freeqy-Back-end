using Freeqy.Api.Infrastructure;
using Freeqy.Application.Features.Portfolios;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Public portfolios, built from the activity log: a user's public Active or Completed projects with role and
/// contribution, the projects they supervised, and the technologies used. Never includes the email or phone number.
/// Private projects and teams, deleted projects, blocked accounts and private portfolios never show.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class PortfolioController(ISender sender) : ApiController
{
    /// <summary>Anyone's portfolio by username (no sign-in needed). Hidden projects are left out.</summary>
    [HttpGet("portfolio/{userName}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PortfolioResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string userName, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetPortfolioQuery(userName), cancellationToken), Ok);

    /// <summary>The caller's own portfolio, with hidden projects flagged, even when it is private.</summary>
    [HttpGet("users/me/portfolio")]
    [ProducesResponseType<PortfolioResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetMyPortfolioQuery(), cancellationToken), Ok);

    /// <summary>Makes the whole portfolio private (404 to everyone else) or public again.</summary>
    [HttpPut("users/me/portfolio/visibility")]
    public async Task<IActionResult> SetVisibility(SetPortfolioVisibilityCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    /// <summary>Keeps one of the caller's portfolio projects off the public portfolio.</summary>
    [HttpPut("users/me/portfolio/hidden-projects/{projectId:guid}")]
    public async Task<IActionResult> Hide(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new HidePortfolioProjectCommand(projectId), cancellationToken), NoContent);

    /// <summary>Shows a hidden project on the public portfolio again.</summary>
    [HttpDelete("users/me/portfolio/hidden-projects/{projectId:guid}")]
    public async Task<IActionResult> Show(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ShowPortfolioProjectCommand(projectId), cancellationToken), NoContent);
}
