using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

[Route("api/v1/users")]
[Authorize]
public sealed class UsersController(ISender sender) : ApiController
{
    // ---------- Discovery ----------

    /// <summary>Searches people by name/username, track, skill, university and availability.</summary>
    [HttpGet]
    [ProducesResponseType<PagedResponse<UserSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Search([FromQuery] SearchUsersQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    /// <summary>A public profile. Never includes the email or phone number.</summary>
    [HttpGet("{id:guid}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PublicProfileResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetPublicProfileQuery(id, null), cancellationToken), Ok);

    [HttpGet("by-username/{userName}")]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<PublicProfileResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetByUserName(string userName, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetPublicProfileQuery(null, userName), cancellationToken), Ok);

    // ---------- My profile ----------

    /// <summary>The caller's full profile plus private account data (email, phone, roles).</summary>
    [HttpGet("me")]
    [ProducesResponseType<MyProfileResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMe(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetMyProfileQuery(), cancellationToken), Ok);

    [HttpPut("me")]
    public async Task<IActionResult> UpdateMe(UpdateProfileCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    [HttpPut("me/username")]
    public async Task<IActionResult> ChangeUserName(ChangeUserNameCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    /// <summary>Changes the password and signs out every device. The client should sign in again.</summary>
    [HttpPut("me/password")]
    public async Task<IActionResult> ChangePassword(ChangePasswordCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    /// <summary>Replaces the skill list. Ids come from GET /catalog/skills or POST /catalog/skills/suggestions.</summary>
    [HttpPut("me/skills")]
    public async Task<IActionResult> SetSkills(SetMySkillsCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    [HttpPut("me/education")]
    public async Task<IActionResult> ReplaceEducation(ReplaceMyEducationCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    [HttpPut("me/certificates")]
    public async Task<IActionResult> ReplaceCertificates(ReplaceMyCertificatesCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    [HttpPut("me/social-links")]
    public async Task<IActionResult> ReplaceSocialLinks(ReplaceMySocialLinksCommand command, CancellationToken cancellationToken) =>
        Match(await sender.Send(command, cancellationToken), NoContent);

    // ---------- Images ----------

    /// <summary>Uploads the profile photo (JPEG, PNG or WebP, max 5 MB).</summary>
    [HttpPut("me/photo")]
    [EnableRateLimiting(RateLimitPolicies.Uploads)]
    [RequestSizeLimit(ImageFiles.MaxBytes + 64 * 1024)]
    [ProducesResponseType<ProfileImageResponse>(StatusCodes.Status200OK)]
    public Task<IActionResult> UploadPhoto(IFormFile file, CancellationToken cancellationToken) =>
        UploadImage(ProfileImageKind.Photo, file, cancellationToken);

    [HttpDelete("me/photo")]
    public async Task<IActionResult> RemovePhoto(CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveProfileImageCommand(ProfileImageKind.Photo), cancellationToken), NoContent);

    /// <summary>Uploads the banner image (JPEG, PNG or WebP, max 5 MB).</summary>
    [HttpPut("me/banner")]
    [EnableRateLimiting(RateLimitPolicies.Uploads)]
    [RequestSizeLimit(ImageFiles.MaxBytes + 64 * 1024)]
    [ProducesResponseType<ProfileImageResponse>(StatusCodes.Status200OK)]
    public Task<IActionResult> UploadBanner(IFormFile file, CancellationToken cancellationToken) =>
        UploadImage(ProfileImageKind.Banner, file, cancellationToken);

    [HttpDelete("me/banner")]
    public async Task<IActionResult> RemoveBanner(CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveProfileImageCommand(ProfileImageKind.Banner), cancellationToken), NoContent);

    // ---------- Admin ----------

    [HttpPost("{id:guid}/block")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> Block(Guid id, BlockRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new BlockUserCommand(id, request.Reason), cancellationToken), NoContent);

    [HttpPost("{id:guid}/unblock")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> Unblock(Guid id, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UnblockUserCommand(id), cancellationToken), NoContent);

    public sealed record BlockRequest(string Reason);

    private async Task<IActionResult> UploadImage(ProfileImageKind kind, IFormFile file, CancellationToken cancellationToken)
    {
        // The form stream is seekable (buffered by ASP.NET Core), which the signature check needs
        await using var stream = file.OpenReadStream();
        var upload = new FileUpload(stream, file.FileName, file.ContentType, file.Length);

        return Match(await sender.Send(new UploadProfileImageCommand(kind, upload), cancellationToken), Ok);
    }
}
