using Freeqy.Api.Infrastructure;
using Freeqy.Application.Features.Legal;
using Freeqy.Domain.Legal;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Terms of use and privacy policy. Anyone reads the current version; signed-in users accept it. When a new version is
/// published, <c>GET users/me</c> returns <c>mustAcceptTerms</c> until they accept it (the API isn't locked).
/// </summary>
[Route("api/v1/legal")]
public sealed class LegalController(ISender sender) : ApiController
{
    /// <summary>The current terms of use. 404 when none was published.</summary>
    [HttpGet("terms")]
    [AllowAnonymous]
    [ProducesResponseType<LegalDocumentResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Terms(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetCurrentLegalDocumentQuery(LegalDocumentType.Terms), cancellationToken), Ok);

    /// <summary>The current privacy policy. 404 when none was published.</summary>
    [HttpGet("privacy")]
    [AllowAnonymous]
    [ProducesResponseType<LegalDocumentResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Privacy(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetCurrentLegalDocumentQuery(LegalDocumentType.Privacy), cancellationToken), Ok);

    /// <summary>Every published version of a document (<c>terms</c> or <c>privacy</c>), newest first.</summary>
    [HttpGet("{type}/versions")]
    [AllowAnonymous]
    [ProducesResponseType<IReadOnlyList<LegalDocumentVersionResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Versions(LegalDocumentType type, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListLegalDocumentVersionsQuery(type), cancellationToken), Ok);

    /// <summary>
    /// The caller accepts documents by id or by type (the current version). Idempotent. A document that is no longer
    /// current is 409 <c>Legal.NotCurrent</c>.
    /// </summary>
    [HttpPost("accept")]
    [Authorize]
    public async Task<IActionResult> Accept(AcceptLegalDocumentsRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(
                new AcceptLegalDocumentsCommand(request.DocumentIds, request.Types, HttpContext.Connection.RemoteIpAddress?.ToString()),
                cancellationToken),
            NoContent);

    public sealed record AcceptLegalDocumentsRequest(IReadOnlyList<Guid>? DocumentIds, IReadOnlyList<LegalDocumentType>? Types);
}

/// <summary>Admins publish new versions of the terms and privacy policy (403 for everyone else).</summary>
[Route("api/v1/admin/legal")]
[Authorize(Roles = Roles.Admin)]
public sealed class AdminLegalController(ISender sender) : ApiController
{
    /// <summary>
    /// Publishes a new version, current at once. <c>version</c> defaults to the next number; a given one must be higher
    /// than the current (409). Give <c>content</c> (markdown), <c>url</c>, or both.
    /// </summary>
    [HttpPost]
    [ProducesResponseType<LegalDocumentResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Publish(PublishLegalDocumentCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), document => StatusCode(StatusCodes.Status201Created, document));
}
