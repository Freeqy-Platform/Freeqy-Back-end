using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Files;
using Freeqy.Domain.Files;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// A project's resources (links and files) and the files attached to its tasks. Any member adds them; the person who
/// added one or a project manager edits or deletes it. Supervisors read and download but change nothing. Files are
/// images (JPEG, PNG, WebP, GIF), PDF, DOCX/XLSX/PPTX, TXT/MD or ZIP, up to 10 MB each and 250 MB per project; they're
/// private and come with signed download links that expire after an hour. Archived and Completed projects are
/// read-only (409). Outsiders get 403 for public projects and 404 for private ones.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class ResourcesController(ISender sender) : ApiController
{
    private const long FileRequestLimit = FileLimits.MaxFileBytes + 64 * 1024;

    // ---------- Resources ----------

    /// <summary>Newest first, with the project's storage use. kind filters links or files.</summary>
    [HttpGet("projects/{projectId:guid}/resources")]
    [ProducesResponseType<ProjectResourcesResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(Guid projectId, [FromQuery] ResourceKind? kind, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListProjectResourcesQuery(projectId, kind), cancellationToken), Ok);

    [HttpGet("resources/{resourceId:guid}")]
    [ProducesResponseType<ProjectResourceResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid resourceId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetProjectResourceQuery(resourceId), cancellationToken), Ok);

    /// <summary>Adds a link (http or https). Up to 100 resources per project.</summary>
    [HttpPost("projects/{projectId:guid}/resources/links")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> AddLink(Guid projectId, LinkRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AddLinkResourceCommand(projectId, request.Title, request.Description, request.Url), cancellationToken),
            id => CreatedAtAction(nameof(Get), new { resourceId = id }, new CreatedResponse(id)));

    /// <summary>Uploads a file (multipart: file, optional title and description). The title defaults to the file name.</summary>
    [HttpPost("projects/{projectId:guid}/resources/files")]
    [EnableRateLimiting(RateLimitPolicies.Uploads)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(FileRequestLimit)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> UploadFile(
        Guid projectId, IFormFile file, [FromForm] string? title, [FromForm] string? description, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        var upload = new FileUpload(stream, file.FileName, file.ContentType, file.Length);
        return Match(await sender.Send(new UploadResourceFileCommand(projectId, upload, title, description), cancellationToken),
            id => CreatedAtAction(nameof(Get), new { resourceId = id }, new CreatedResponse(id)));
    }

    /// <summary>The person who added it or a manager. url is for links only (null keeps it).</summary>
    [HttpPut("resources/{resourceId:guid}")]
    public async Task<IActionResult> Update(Guid resourceId, UpdateRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateResourceCommand(resourceId, request.Title, request.Description, request.Url), cancellationToken), NoContent);

    /// <summary>The person who added it or a manager. A file is deleted from storage too.</summary>
    [HttpDelete("resources/{resourceId:guid}")]
    public async Task<IActionResult> Delete(Guid resourceId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteResourceCommand(resourceId), cancellationToken), NoContent);

    // ---------- Task attachments ----------

    [HttpGet("tasks/{taskId:guid}/attachments")]
    [ProducesResponseType<IReadOnlyList<TaskAttachmentResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TaskAttachments(Guid taskId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListTaskAttachmentsQuery(taskId), cancellationToken), Ok);

    /// <summary>Any member attaches a file (multipart: file). Up to 20 per task.</summary>
    [HttpPost("tasks/{taskId:guid}/attachments")]
    [EnableRateLimiting(RateLimitPolicies.Uploads)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(FileRequestLimit)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> AttachToTask(Guid taskId, IFormFile file, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        var upload = new FileUpload(stream, file.FileName, file.ContentType, file.Length);
        return Match(await sender.Send(new UploadTaskAttachmentCommand(taskId, upload), cancellationToken),
            id => CreatedAtAction(nameof(TaskAttachments), new { taskId }, new CreatedResponse(id)));
    }

    /// <summary>The uploader or a manager.</summary>
    [HttpDelete("tasks/{taskId:guid}/attachments/{attachmentId:guid}")]
    public async Task<IActionResult> DeleteTaskAttachment(Guid taskId, Guid attachmentId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteTaskAttachmentCommand(taskId, attachmentId), cancellationToken), NoContent);

    public sealed record LinkRequest(string Title, string Url, string? Description = null);

    public sealed record UpdateRequest(string Title, string? Description = null, string? Url = null);

    public sealed record CreatedResponse(Guid Id);
}
