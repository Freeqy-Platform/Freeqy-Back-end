using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Files;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Common;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Messaging;

/// <param name="Content">Null when the message was deleted; may be empty when the message only carries files.</param>
/// <param name="Attachments">The files sent with the message, with signed download links. Null where they aren't loaded
/// (the last message in conversation lists).</param>
public sealed record MessageResponse(
    Guid Id,
    Guid ConversationId,
    Guid SenderId,
    string? Content,
    DateTime SentAt,
    DateTime? EditedAt,
    bool IsDeleted,
    IReadOnlyList<MessageAttachmentResponse>? Attachments = null);

public sealed record MessageAttachmentResponse(Guid Id, FileDownloadResponse File);

public sealed record ConversationUserResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

/// <param name="LastReadAt">Lets clients show who has seen a message (replaces per-message read receipts).</param>
public sealed record ParticipantResponse(
    Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, DateTime JoinedAt, DateTime LastReadAt);

/// <param name="Title">The other user's name for a DM, the team or project name, or the channel name.</param>
/// <param name="CanWrite">False when the caller left (read-only history), the conversation is archived, or (for a DM) the two users are blocked either way.</param>
/// <param name="OtherUser">Set for direct conversations.</param>
public sealed record ConversationSummaryResponse(
    Guid Id,
    ConversationType Type,
    string Title,
    Guid? TeamId,
    Guid? ProjectId,
    bool IsPrivate,
    bool IsArchived,
    bool CanWrite,
    ConversationUserResponse? OtherUser,
    MessageResponse? LastMessage,
    int UnreadCount,
    DateTime LastReadAt,
    DateTime? LastMessageAt);

/// <param name="Participants">Active participants only.</param>
public sealed record ConversationDetailsResponse(
    Guid Id,
    ConversationType Type,
    string Title,
    string? Description,
    Guid? TeamId,
    Guid? ProjectId,
    bool IsPrivate,
    bool IsArchived,
    bool CanWrite,
    DateTime CreatedAt,
    IReadOnlyList<ParticipantResponse> Participants);

/// <param name="Items">Oldest first.</param>
/// <param name="NextBefore">Pass as <c>before</c> to load older messages; null when there are none.</param>
public sealed record MessagesPageResponse(IReadOnlyList<MessageResponse> Items, DateTime? NextBefore);

/// <param name="IsGeneral">The project's main conversation (#general).</param>
/// <param name="IsMember">False for a private channel the caller (an Owner or Lead) manages but isn't in.</param>
public sealed record ChannelResponse(
    Guid Id,
    string Name,
    string? Description,
    bool IsGeneral,
    bool IsPrivate,
    bool IsArchived,
    bool IsMember,
    bool CanWrite,
    int UnreadCount);

/// <summary>
/// Pushes chat changes to connected clients. Implemented with SignalR in the Api project.
/// Called from domain event handlers, so only after the change is saved.
/// </summary>
public interface IChatNotifier
{
    Task MessagePostedAsync(MessageResponse message, CancellationToken cancellationToken);
    Task MessageEditedAsync(MessageResponse message, CancellationToken cancellationToken);
    Task MessageDeletedAsync(Guid conversationId, Guid messageId, CancellationToken cancellationToken);
    Task ConversationReadAsync(Guid conversationId, Guid userId, DateTime readAt, CancellationToken cancellationToken);
    Task ParticipantAddedAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Also takes the user's open connections out of the conversation's group.</summary>
    Task ParticipantRemovedAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken);
}

internal static class ConversationQueries
{
    /// <summary>A conversation with only the caller's participant row loaded (enough to check read/write access).</summary>
    public static Task<Conversation?> LoadForUserAsync(
        this IApplicationDbContext db, Guid conversationId, Guid userId, CancellationToken cancellationToken) =>
        db.Conversations
            .Include(c => c.Participants.Where(p => p.UserId == userId))
            .FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);

    /// <summary>Who belongs in a project's #general and public channels: its members plus the owning team's Owner and Admins.</summary>
    public static IReadOnlySet<Guid> ProjectParticipants(Project project, Team? owningTeam) =>
        project.Members.Select(m => m.UserId)
            .Concat(owningTeam?.Members.Where(m => m.Role is TeamRole.Owner or TeamRole.Admin).Select(m => m.UserId) ?? [])
            .ToHashSet();

    /// <summary>The message with the attachments loaded on it.</summary>
    public static MessageResponse ToResponse(this Message m, IFileStorage storage, DateTime now) =>
        new(m.Id, m.ConversationId, m.SenderId, m.Content, m.SentAt, m.EditedAt, m.DeletedAt != null,
            m.Attachments.OrderBy(a => a.FileName).Select(a => a.ToResponse(storage, now)).ToList());

    public static MessageAttachmentResponse ToResponse(this MessageAttachment a, IFileStorage storage, DateTime now) =>
        new(a.Id, storage.Sign(a.StorageKey, a.FileName, a.ContentType, a.SizeBytes, now));

    /// <summary>The attachments of <paramref name="messageIds"/>, by message (messages without files are missing).</summary>
    public static async Task<Dictionary<Guid, List<MessageAttachmentResponse>>> AttachmentsOfAsync(
        this IApplicationDbContext db, IReadOnlyCollection<Guid> messageIds, IFileStorage storage, DateTime now, CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0)
            return [];

        var ids = messageIds.ToList();
        var attachments = await db.MessageAttachments.AsNoTracking()
            .Where(a => ids.Contains(a.MessageId))
            .OrderBy(a => a.FileName)
            .ToListAsync(cancellationToken);

        return attachments.GroupBy(a => a.MessageId).ToDictionary(g => g.Key, g => g.Select(a => a.ToResponse(storage, now)).ToList());
    }

    /// <summary>Titles (and the other user for DMs) for a set of conversations, as the caller sees them.</summary>
    public static async Task<IReadOnlyDictionary<Guid, (string Title, ConversationUserResponse? OtherUser)>> TitlesAsync(
        this IApplicationDbContext db,
        IReadOnlyCollection<(Guid Id, ConversationType Type, Guid? TeamId, Guid? ProjectId, string? Name)> conversations,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var teamIds = conversations.Where(c => c.TeamId != null).Select(c => c.TeamId!.Value).Distinct().ToList();
        var projectIds = conversations.Where(c => c.Type == ConversationType.Project).Select(c => c.ProjectId!.Value).Distinct().ToList();
        var directIds = conversations.Where(c => c.Type == ConversationType.Direct).Select(c => c.Id).ToList();

        // Deleted teams and projects keep their names on the archived conversations
        var teams = teamIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Teams.IgnoreQueryFilters().Where(t => teamIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);
        var projects = projectIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Projects.IgnoreQueryFilters().Where(p => projectIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);
        var others = directIds.Count == 0
            ? new Dictionary<Guid, ConversationUserResponse>()
            : await db.ConversationParticipants
                .Where(p => directIds.Contains(p.ConversationId) && p.UserId != userId)
                .Join(db.Users, p => p.UserId, u => u.Id, (p, u) => new
                {
                    p.ConversationId,
                    User = new ConversationUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl)
                })
                .ToDictionaryAsync(x => x.ConversationId, x => x.User, cancellationToken);

        return conversations.ToDictionary(c => c.Id, c => c.Type switch
        {
            ConversationType.Direct when others.TryGetValue(c.Id, out var other) =>
                ($"{other.FirstName} {other.LastName}".Trim(), (ConversationUserResponse?)other),
            ConversationType.Team => (teams.GetValueOrDefault(c.TeamId!.Value, string.Empty), null),
            ConversationType.Project => (projects.GetValueOrDefault(c.ProjectId!.Value, string.Empty), null),
            ConversationType.Channel => ($"#{c.Name}", null),
            _ => (string.Empty, null)
        });
    }

    /// <summary>
    /// Success when the user may post: <see cref="Conversation.CheckCanWrite"/>, and for a direct conversation the two
    /// users aren't blocked either way (a blocked DM is read-only while the block lasts).
    /// </summary>
    public static async Task<Result> CheckCanWriteAsync(
        this IApplicationDbContext db, Conversation conversation, Guid userId, CancellationToken cancellationToken)
    {
        var writable = conversation.CheckCanWrite(userId);
        if (writable.IsFailure)
            return writable;

        if (conversation.Type == ConversationType.Direct && await db.IsDirectBlockedAsync(conversation.Id, userId, cancellationToken))
            return MessagingErrors.ReadOnly;

        return Result.Success();
    }

    /// <summary>
    /// True when the other user of the direct conversation and <paramref name="userId"/> are blocked either way, or the
    /// other user deleted their account (the history stays readable, nobody can write to it).
    /// </summary>
    public static Task<bool> IsDirectBlockedAsync(
        this IApplicationDbContext db, Guid conversationId, Guid userId, CancellationToken cancellationToken)
    {
        var blocked = db.BlockedWith(userId);
        var deleted = db.Users.Where(u => u.AccountDeletedAt != null).Select(u => u.Id);
        return db.ConversationParticipants
            .Where(p => p.ConversationId == conversationId && p.UserId != userId)
            .AnyAsync(p => blocked.Contains(p.UserId) || deleted.Contains(p.UserId), cancellationToken);
    }

    public static async Task<ConversationDetailsResponse> DetailsAsync(
        this IApplicationDbContext db, Conversation conversation, Guid userId, CancellationToken cancellationToken)
    {
        var participants = await db.ConversationParticipants
            .Where(p => p.ConversationId == conversation.Id && p.LeftAt == null)
            .Join(db.Users, p => p.UserId, u => u.Id, (p, u) => new { p, u })
            .OrderBy(x => x.p.JoinedAt)
            .Select(x => new ParticipantResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl, x.p.JoinedAt, x.p.LastReadAt))
            .ToListAsync(cancellationToken);

        var titles = await db.TitlesAsync(
            [(conversation.Id, conversation.Type, conversation.TeamId, conversation.ProjectId, conversation.Name)], userId, cancellationToken);

        return new ConversationDetailsResponse(
            conversation.Id,
            conversation.Type,
            titles[conversation.Id].Title,
            conversation.Description,
            conversation.TeamId,
            conversation.ProjectId,
            conversation.IsPrivate,
            conversation.IsArchived,
            (await db.CheckCanWriteAsync(conversation, userId, cancellationToken)).IsSuccess,
            conversation.CreatedAt,
            participants);
    }
}

internal static class MessagingRules
{
    public static IRuleBuilderOptions<T, string> MessageContent<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Must(c => !string.IsNullOrWhiteSpace(c)).WithMessage("Message can't be empty.")
            .MaximumLength(Message.ContentMaxLength);

    public static IRuleBuilderOptions<T, string> ChannelName<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Must(n => Conversation.CleanChannelName(n).Length is > 0 and <= Conversation.ChannelNameMaxLength)
            .WithMessage($"Name must be 1 to {Conversation.ChannelNameMaxLength} characters.");
}
