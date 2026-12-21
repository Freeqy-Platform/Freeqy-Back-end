using System.Text.Json;
using Freeqy.Api.Infrastructure;
using Freeqy.Application.Features.Account;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Account deletion (with a 14-day grace period) and the personal data export. Signing in during the grace period and
/// cancelling stops the deletion; then a background job anonymizes the account as "Deleted user".
/// </summary>
[Route("api/v1/users/me")]
[Authorize]
public sealed class AccountController(ISender sender, IOptions<JsonOptions> jsonOptions) : ApiController
{
    /// <summary>Whether a deletion is pending and whether it is confirmed with a password or an emailed code.</summary>
    [HttpGet("deletion")]
    [ProducesResponseType<AccountDeletionStatusResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDeletion(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetAccountDeletionStatusQuery(), cancellationToken), Ok);

    /// <summary>Emails a 6-digit confirmation code (valid a few minutes) to an account without a password. 409 when it has one.</summary>
    [HttpPost("deletion/code")]
    [EnableRateLimiting(RateLimitPolicies.Authentication)]
    public async Task<IActionResult> SendDeletionCode(CancellationToken cancellationToken) =>
        Match(await sender.Send(new SendAccountDeletionCodeCommand(), cancellationToken), NoContent);

    /// <summary>
    /// Schedules the deletion in 14 days. Send <c>password</c>, or <c>code</c> for an account without a password (400 when
    /// wrong). 409 while the caller owns a project or team. Signs out every device (refresh tokens revoked).
    /// </summary>
    [HttpPost("deletion")]
    [EnableRateLimiting(RateLimitPolicies.Authentication)]
    [ProducesResponseType<AccountDeletionStatusResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RequestDeletion(RequestAccountDeletionCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), Ok);

    /// <summary>Cancels a pending deletion. 409 when none is pending.</summary>
    [HttpDelete("deletion")]
    public async Task<IActionResult> CancelDeletion(CancellationToken cancellationToken) =>
        Match(await sender.Send(new CancelAccountDeletionCommand(), cancellationToken), NoContent);

    /// <summary>
    /// Downloads everything kept about the caller as a JSON file (<c>freeqy-export-yyyy-MM-dd.json</c>); uploaded files come
    /// as signed links valid 24 hours. Once an hour per user (409 sooner).
    /// </summary>
    [HttpGet("export")]
    [Produces("application/json")]
    [ProducesResponseType<AccountExportResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Export(CancellationToken cancellationToken) =>
        Match(await sender.Send(new ExportMyDataQuery(), cancellationToken), export =>
        {
            var options = new JsonSerializerOptions(jsonOptions.Value.JsonSerializerOptions) { WriteIndented = true };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(export, options);
            return File(bytes, "application/json", $"freeqy-export-{export.ExportedAt:yyyy-MM-dd}.json");
        });
}
