using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Showcases;
using Freeqy.Domain.Showcases;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// A project's showcase: summary, markdown body, demo and repo links, up to 5 extra links and up to 8 public images (one
/// is the cover). The project's Owner/Lead (with the owning team's Owner/Admins) edit it; members and supervisors read the
/// draft. The public page needs no sign-in and shows the showcase only when it is published and the project is Public and
/// Completed (404 otherwise). Never contains an email or phone number. Outsiders on the edit routes: public 403, private 404.
/// </summary>
[Route("api/v1/projects/{projectId:guid}/showcase")]
[Authorize]
public sealed class ShowcaseController(ISender sender) : ApiController
{
    private const long ImageRequestLimit = ImageFiles.MaxBytes + 64 * 1024;

    /// <summary>The public page, with the members, their roles and contribution.</summary>
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.PublicSearch)]
    [AllowAnonymous]
    [ProducesResponseType<ShowcaseResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetShowcaseQuery(projectId), cancellationToken), Ok);

    /// <summary>The showcase for the project's members and supervisors, live or not.</summary>
    [HttpGet("draft")]
    [ProducesResponseType<ShowcaseDraftResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Draft(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetShowcaseDraftQuery(projectId), cancellationToken), Ok);

    /// <summary>Writes the text and links (creates the showcase the first time). Empty fields are cleared; links are replaced.</summary>
    [HttpPut]
    public async Task<IActionResult> Update(Guid projectId, UpdateRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateShowcaseCommand(
            projectId, request.Summary, request.Body, request.DemoUrl, request.RepoUrl, request.Links), cancellationToken), NoContent);

    /// <summary>Publishes it (needs a summary). It is live while the project is Public and Completed.</summary>
    [HttpPost("publish")]
    public async Task<IActionResult> Publish(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new PublishShowcaseCommand(projectId, Publish: true), cancellationToken), NoContent);

    [HttpPost("unpublish")]
    public async Task<IActionResult> Unpublish(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new PublishShowcaseCommand(projectId, Publish: false), cancellationToken), NoContent);

    /// <summary>Adds an image (multipart: file, optional caption). JPEG, PNG or WebP up to 5 MB; up to 8.</summary>
    [HttpPost("images")]
    [EnableRateLimiting(RateLimitPolicies.Uploads)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ImageRequestLimit)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> AddImage(Guid projectId, IFormFile file, [FromForm] string? caption, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        var upload = new FileUpload(stream, file.FileName, file.ContentType, file.Length);
        return Match(await sender.Send(new UploadShowcaseImageCommand(projectId, upload, caption), cancellationToken),
            id => CreatedAtAction(nameof(Draft), new { projectId }, new CreatedResponse(id)));
    }

    /// <summary>The new order of the images: every image id once.</summary>
    [HttpPut("images/order")]
    public async Task<IActionResult> Reorder(Guid projectId, ReorderRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ReorderShowcaseImagesCommand(projectId, request.ImageIds), cancellationToken), NoContent);

    [HttpPut("images/{imageId:guid}")]
    public async Task<IActionResult> UpdateImage(Guid projectId, Guid imageId, CaptionRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateShowcaseImageCommand(projectId, imageId, request.Caption), cancellationToken), NoContent);

    /// <summary>Makes the image the cover.</summary>
    [HttpPut("images/{imageId:guid}/cover")]
    public async Task<IActionResult> SetCover(Guid projectId, Guid imageId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SetShowcaseCoverCommand(projectId, imageId), cancellationToken), NoContent);

    /// <summary>Deletes the image. A deleted cover passes to the first remaining image.</summary>
    [HttpDelete("images/{imageId:guid}")]
    public async Task<IActionResult> DeleteImage(Guid projectId, Guid imageId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteShowcaseImageCommand(projectId, imageId), cancellationToken), NoContent);

    public sealed record UpdateRequest(string? Summary, string? Body, string? DemoUrl, string? RepoUrl, IReadOnlyList<ShowcaseLinkInput>? Links);

    public sealed record ReorderRequest(IReadOnlyList<Guid> ImageIds);

    public sealed record CaptionRequest(string? Caption);

    public sealed record CreatedResponse(Guid Id);
}
