using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Messaging;
using Freeqy.Domain.Files;
using Freeqy.Domain.Messaging;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Conversations: DMs, team conversations, project #general and channels. Anyone who isn't a participant gets 404.
/// Participants who left keep read-only access to the history up to the time they left.
/// Realtime events come from the SignalR hub at /hubs/chat.
/// </summary>
[Route("api/v1/conversations")]
[Authorize]
public sealed class ConversationsController(ISender sender) : ApiController
{
    [HttpGet]
    [ProducesResponseType<PagedResponse<ConversationSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] ListConversationsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    [HttpGet("{conversationId:guid}")]
    [ProducesResponseType<ConversationDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid conversationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetConversationQuery(conversationId), cancellationToken), Ok);

    /// <summary>Opens (or returns) the caller's DM with a user. Returns the conversation id.</summary>
    [HttpPost("direct")]
    [EnableRateLimiting(RateLimitPolicies.DirectConversations)]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> StartDirect(DirectRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new StartDirectConversationCommand(request.UserId), cancellationToken), id => Ok(new CreatedResponse(id)));

    /// <summary>Marks everything up to now as read for the caller.</summary>
    [HttpPost("{conversationId:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid conversationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new MarkConversationReadCommand(conversationId), cancellationToken), NoContent);

    // ---------- Messages ----------

    /// <summary>Newest page first (items oldest first). Pass nextBefore back as before for older messages.</summary>
    [HttpGet("{conversationId:guid}/messages")]
    [ProducesResponseType<MessagesPageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Messages(
        Guid conversationId, [FromQuery] DateTime? before, [FromQuery] int? limit, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMessagesQuery(conversationId, before, limit ?? ListMessagesQuery.DefaultLimit), cancellationToken), Ok);

    [HttpPost("{conversationId:guid}/messages")]
    [EnableRateLimiting(RateLimitPolicies.Messages)]
    [ProducesResponseType<MessageResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Send(Guid conversationId, MessageRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new SendMessageCommand(conversationId, request.Content), cancellationToken),
            message => StatusCode(StatusCodes.Status201Created, message));

    /// <summary>
    /// A message with 1 to 5 files (multipart: files, optional content). Same file rules as project resources; files in
    /// a project's channels count toward the project's 250 MB, others toward the sender's 250 MB.
    /// </summary>
    [HttpPost("{conversationId:guid}/messages/files")]
    [EnableRateLimiting(RateLimitPolicies.Uploads)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(Message.MaxAttachments * FileLimits.MaxFileBytes + 256 * 1024)]
    [ProducesResponseType<MessageResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> SendWithFiles(
        Guid conversationId, [FromForm] string? content, [FromForm] List<IFormFile> files, CancellationToken cancellationToken)
    {
        var streams = new List<Stream>();
        try
        {
            var uploads = files.Select(f =>
            {
                var stream = f.OpenReadStream();
                streams.Add(stream);
                return new FileUpload(stream, f.FileName, f.ContentType, f.Length);
            }).ToList();

            return Match(await sender.Send(new SendMessageWithFilesCommand(conversationId, content, uploads), cancellationToken),
                message => StatusCode(StatusCodes.Status201Created, message));
        }
        finally
        {
            foreach (var stream in streams)
                await stream.DisposeAsync();
        }
    }

    /// <summary>Author only, within 15 minutes.</summary>
    [HttpPut("{conversationId:guid}/messages/{messageId:guid}")]
    [EnableRateLimiting(RateLimitPolicies.Messages)]
    [ProducesResponseType<MessageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Edit(Guid conversationId, Guid messageId, MessageRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new EditMessageCommand(conversationId, messageId, request.Content), cancellationToken), Ok);

    /// <summary>Author only, within 15 minutes. The message stays as a "deleted" placeholder; its files are deleted.</summary>
    [HttpDelete("{conversationId:guid}/messages/{messageId:guid}")]
    public async Task<IActionResult> Delete(Guid conversationId, Guid messageId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteMessageCommand(conversationId, messageId), cancellationToken), NoContent);

    // ---------- Team conversation ----------

    /// <summary>The team's conversation, for its members.</summary>
    [HttpGet("~/api/v1/teams/{teamId:guid}/conversation")]
    [ProducesResponseType<ConversationDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TeamConversation(Guid teamId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetTeamConversationQuery(teamId), cancellationToken), Ok);

    public sealed record CreatedResponse(Guid Id);

    public sealed record DirectRequest(Guid UserId);

    public sealed record MessageRequest(string Content);
}

/// <summary>
/// A project's #general and channels. Project participants see them; Owner/Leads create, rename and archive channels
/// and manage private channel members.
/// </summary>
[Route("api/v1/projects/{projectId:guid}/channels")]
[Authorize]
public sealed class ProjectChannelsController(ISender sender) : ApiController
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ChannelResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(Guid projectId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListProjectChannelsQuery(projectId), cancellationToken), Ok);

    /// <summary>Public channels include every project participant; private ones the creator and memberIds.</summary>
    [HttpPost]
    [ProducesResponseType<ConversationsController.CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create(Guid projectId, CreateChannelRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CreateChannelCommand(projectId, request.Name, request.Description, request.IsPrivate, request.MemberIds), cancellationToken),
            id => StatusCode(StatusCodes.Status201Created, new ConversationsController.CreatedResponse(id)));

    [HttpPut("{channelId:guid}")]
    public async Task<IActionResult> Update(Guid projectId, Guid channelId, ChannelRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateChannelCommand(projectId, channelId, request.Name, request.Description), cancellationToken), NoContent);

    [HttpPost("{channelId:guid}/archive")]
    public async Task<IActionResult> Archive(Guid projectId, Guid channelId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ArchiveChannelCommand(projectId, channelId), cancellationToken), NoContent);

    [HttpPost("{channelId:guid}/members")]
    public async Task<IActionResult> AddMember(Guid projectId, Guid channelId, ChannelMemberRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new AddChannelMemberCommand(projectId, channelId, request.UserId), cancellationToken), NoContent);

    [HttpDelete("{channelId:guid}/members/{userId:guid}")]
    public async Task<IActionResult> RemoveMember(Guid projectId, Guid channelId, Guid userId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RemoveChannelMemberCommand(projectId, channelId, userId), cancellationToken), NoContent);

    public sealed record CreateChannelRequest(string Name, string? Description, bool IsPrivate, IReadOnlyCollection<Guid>? MemberIds);

    public sealed record ChannelRequest(string Name, string? Description);

    public sealed record ChannelMemberRequest(Guid UserId);
}
