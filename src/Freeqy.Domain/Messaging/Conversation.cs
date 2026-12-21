using Freeqy.Domain.Common;
using Freeqy.Domain.Files;
using Freeqy.Domain.Projects;

namespace Freeqy.Domain.Messaging;

public enum ConversationType
{
    /// <summary>Two users.</summary>
    Direct = 1,

    /// <summary>Every member of a team.</summary>
    Team = 2,

    /// <summary>A project's #general: its members plus the owning team's Owner and Admins.</summary>
    Project = 3,

    /// <summary>An extra channel in a project, public (all project participants) or private (chosen members).</summary>
    Channel = 4
}

public sealed record ParticipantAdded(Guid ConversationId, Guid UserId) : IDomainEvent;

/// <summary>The user left, was removed or lost access. They keep read-only access to the history up to now.</summary>
public sealed record ParticipantRemoved(Guid ConversationId, Guid UserId) : IDomainEvent;

public sealed record ConversationRead(Guid ConversationId, Guid UserId, DateTime ReadAt) : IDomainEvent;

/// <summary>
/// A place where users exchange messages. Rules:
/// <list type="bullet">
/// <item>Only participants can read it. A participant who left reads the history up to <see cref="ConversationParticipant.LeftAt"/>.</item>
/// <item>Only active participants post, and nobody posts in an archived conversation.</item>
/// <item>Team, project and public channel participants follow team/project membership (<see cref="SyncParticipants"/>);
/// private channel members are picked by the project's Owner or Leads.</item>
/// <item>Read state is one <see cref="ConversationParticipant.LastReadAt"/> per participant, not per message.</item>
/// </list>
/// </summary>
public sealed class Conversation : Entity, IAuditable
{
    public const int ChannelNameMaxLength = 50;
    public const int ChannelDescriptionMaxLength = 500;
    public const int MaxChannelsPerProject = 20;
    public const string GeneralChannelName = "general";

    private readonly List<ConversationParticipant> _participants = [];

    private Conversation() { }

    public ConversationType Type { get; private set; }
    public Guid? TeamId { get; private set; }
    public Guid? ProjectId { get; private set; }

    /// <summary>Both user ids in a fixed order, so a pair of users has at most one direct conversation.</summary>
    public string? DirectKey { get; private set; }

    /// <summary>Channel name (without '#').</summary>
    public string? Name { get; private set; }
    public string? NormalizedName { get; private set; }
    public string? Description { get; private set; }
    public bool IsPrivate { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ArchivedAt { get; private set; }
    public DateTime? LastMessageAt { get; private set; }

    public bool IsArchived => ArchivedAt is not null;

    /// <summary>
    /// Every participant, including the ones who left. Handlers may load only the caller's row;
    /// <see cref="SyncParticipants"/> and the channel member methods need them all.
    /// </summary>
    public IReadOnlyCollection<ConversationParticipant> Participants => _participants.AsReadOnly();

    public static string DirectKeyFor(Guid a, Guid b)
    {
        var (first, second) = string.CompareOrdinal(a.ToString("N"), b.ToString("N")) < 0 ? (a, b) : (b, a);
        return $"{first:N}:{second:N}";
    }

    public static Result<Conversation> StartDirect(Guid starterId, Guid otherId, DateTime now)
    {
        if (starterId == otherId)
            return MessagingErrors.CannotMessageYourself;

        var conversation = new Conversation { Type = ConversationType.Direct, DirectKey = DirectKeyFor(starterId, otherId) };
        conversation.AddParticipant(starterId, now);
        conversation.AddParticipant(otherId, now);
        return conversation;
    }

    public static Conversation ForTeam(Guid teamId, IEnumerable<Guid> memberIds, DateTime now)
    {
        var conversation = new Conversation { Type = ConversationType.Team, TeamId = teamId };
        foreach (var userId in memberIds.Distinct())
            conversation.AddParticipant(userId, now);
        return conversation;
    }

    public static Conversation ForProject(Guid projectId, IEnumerable<Guid> participantIds, DateTime now)
    {
        var conversation = new Conversation
        {
            Type = ConversationType.Project,
            ProjectId = projectId,
            Name = GeneralChannelName,
            NormalizedName = NormalizeChannelName(GeneralChannelName)
        };
        foreach (var userId in participantIds.Distinct())
            conversation.AddParticipant(userId, now);
        return conversation;
    }

    /// <summary>
    /// A new channel in a project. A public channel starts with every project participant; a private one
    /// with the creator and <paramref name="memberIds"/>, which the caller has checked are project participants.
    /// </summary>
    public static Result<Conversation> CreateChannel(
        ProjectActor actor,
        Guid projectId,
        string name,
        string? description,
        bool isPrivate,
        IReadOnlyCollection<Guid> projectParticipants,
        IReadOnlyCollection<Guid> memberIds,
        DateTime now)
    {
        if (!actor.CanManage)
            return MessagingErrors.ChannelNotAllowed;

        if (isPrivate && memberIds.Any(id => !projectParticipants.Contains(id)))
            return MessagingErrors.NotProjectParticipant;

        var conversation = new Conversation { Type = ConversationType.Channel, ProjectId = projectId, IsPrivate = isPrivate };
        conversation.SetChannelDetails(name, description);

        var members = isPrivate ? memberIds.Append(actor.UserId) : projectParticipants;
        foreach (var userId in members.Distinct())
            conversation.AddParticipant(userId, now);

        return conversation;
    }

    /// <summary>Channel names are trimmed, a leading '#' is dropped and inner spaces become dashes.</summary>
    public static string CleanChannelName(string name) =>
        string.Join('-', name.Trim().TrimStart('#').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string NormalizeChannelName(string name) => CleanChannelName(name).ToUpperInvariant();

    public ConversationParticipant? ParticipantOf(Guid userId) => _participants.FirstOrDefault(p => p.UserId == userId);

    /// <summary>A participant who hasn't left.</summary>
    public bool IsActiveParticipant(Guid userId) => ParticipantOf(userId) is { IsActive: true };

    public bool CanRead(Guid userId) => ParticipantOf(userId) is not null;

    /// <summary>Success when the user may post: an active participant of a conversation that isn't archived.</summary>
    public Result CheckCanWrite(Guid userId)
    {
        var participant = ParticipantOf(userId);
        if (participant is null)
            return MessagingErrors.NotFound;

        if (!participant.IsActive || IsArchived)
            return MessagingErrors.ReadOnly;

        return Result.Success();
    }

    /// <param name="files">Already stored files to attach (up to <see cref="Message.MaxAttachments"/>). With files, the
    /// text may be empty.</param>
    public Result<Message> Post(Guid senderId, string content, DateTime now, IReadOnlyList<UploadedFile>? files = null)
    {
        var allowed = CheckCanWrite(senderId);
        if (allowed.IsFailure)
            return allowed.Error;

        files ??= [];
        if (files.Count > Message.MaxAttachments)
            return MessagingErrors.TooManyAttachments;

        if (string.IsNullOrWhiteSpace(content) && files.Count == 0)
            return MessagingErrors.EmptyMessage;

        var message = Message.Create(this, senderId, content.Trim(), now, files);
        LastMessageAt = now;
        ParticipantOf(senderId)!.MarkRead(now);
        return message;
    }

    /// <summary>Moves the caller's read marker to now (or to when they left).</summary>
    public Result MarkRead(Guid userId, DateTime now)
    {
        var participant = ParticipantOf(userId);
        if (participant is null)
            return MessagingErrors.NotFound;

        var readAt = participant.LeftAt ?? now;
        participant.MarkRead(readAt);
        Raise(new ConversationRead(Id, userId, readAt));
        return Result.Success();
    }

    /// <summary>
    /// Makes the active participants match <paramref name="allowed"/>. Users who are missing are added (or come back
    /// with full history); participants who aren't allowed anymore become read-only. Private channels never
    /// gain members this way, they only lose the ones who left the project.
    /// </summary>
    public void SyncParticipants(IReadOnlySet<Guid> allowed, DateTime now)
    {
        if (Type == ConversationType.Direct)
            throw new InvalidOperationException("Direct conversations don't follow a membership list.");

        foreach (var participant in _participants.Where(p => p.IsActive && !allowed.Contains(p.UserId)).ToList())
            RemoveParticipant(participant, now);

        if (IsPrivate)
            return;

        foreach (var userId in allowed)
            AddParticipant(userId, now);
    }

    /// <summary>The team or project was deleted: nobody posts anymore, participants keep reading.</summary>
    public void Archive(DateTime now) => ArchivedAt ??= now;

    // ---------- Channels ----------

    public Result UpdateChannel(ProjectActor actor, string name, string? description)
    {
        var allowed = CheckChannelManager(actor);
        if (allowed.IsFailure)
            return allowed;

        SetChannelDetails(name, description);
        return Result.Success();
    }

    public Result ArchiveChannel(ProjectActor actor, DateTime now)
    {
        var allowed = CheckChannelManager(actor);
        if (allowed.IsFailure)
            return allowed;

        Archive(now);
        return Result.Success();
    }

    /// <summary>Owner/Lead add a project participant to a private channel.</summary>
    public Result AddChannelMember(ProjectActor actor, Guid userId, bool isProjectParticipant, DateTime now)
    {
        var allowed = CheckChannelManager(actor);
        if (allowed.IsFailure)
            return allowed;

        if (!IsPrivate)
            return MessagingErrors.NotPrivateChannel;

        if (!isProjectParticipant)
            return MessagingErrors.NotProjectParticipant;

        if (IsActiveParticipant(userId))
            return MessagingErrors.AlreadyInChannel;

        AddParticipant(userId, now);
        return Result.Success();
    }

    /// <summary>Owner/Lead remove someone from a private channel; any member can remove themselves.</summary>
    public Result RemoveChannelMember(ProjectActor actor, Guid userId, DateTime now)
    {
        if (Type != ConversationType.Channel)
            return MessagingErrors.NotAChannel;

        if (actor.UserId != userId && !actor.CanManage)
            return MessagingErrors.ChannelNotAllowed;

        if (IsArchived)
            return MessagingErrors.ChannelArchived;

        if (!IsPrivate)
            return MessagingErrors.NotPrivateChannel;

        var participant = ParticipantOf(userId);
        if (participant is not { IsActive: true })
            return MessagingErrors.NotInChannel;

        RemoveParticipant(participant, now);
        return Result.Success();
    }

    private Result CheckChannelManager(ProjectActor actor)
    {
        if (Type != ConversationType.Channel)
            return MessagingErrors.NotAChannel;

        if (!actor.CanManage)
            return MessagingErrors.ChannelNotAllowed;

        if (IsArchived)
            return MessagingErrors.ChannelArchived;

        return Result.Success();
    }

    private void SetChannelDetails(string name, string? description)
    {
        Name = CleanChannelName(name);
        NormalizedName = NormalizeChannelName(name);
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }

    private void AddParticipant(Guid userId, DateTime now)
    {
        var existing = ParticipantOf(userId);
        if (existing is { IsActive: true })
            return;

        if (existing is not null)
            existing.Rejoin(now);
        else
            _participants.Add(ConversationParticipant.Create(Id, userId, now));

        Raise(new ParticipantAdded(Id, userId));
    }

    private void RemoveParticipant(ConversationParticipant participant, DateTime now)
    {
        participant.Leave(now);
        Raise(new ParticipantRemoved(Id, participant.UserId));
    }
}

public sealed class ConversationParticipant : Entity
{
    private ConversationParticipant() { }

    public Guid ConversationId { get; private set; }
    public Guid UserId { get; private set; }
    public DateTime JoinedAt { get; private set; }

    /// <summary>Messages sent after this are unread. Starts at the join time, so old history isn't counted as unread.</summary>
    public DateTime LastReadAt { get; private set; }

    /// <summary>Set while the user is out: they read the history up to this time and can't post.</summary>
    public DateTime? LeftAt { get; private set; }

    public bool IsActive => LeftAt is null;

    internal static ConversationParticipant Create(Guid conversationId, Guid userId, DateTime now) =>
        new() { ConversationId = conversationId, UserId = userId, JoinedAt = now, LastReadAt = now };

    internal void MarkRead(DateTime at)
    {
        if (at > LastReadAt)
            LastReadAt = at;
    }

    internal void Leave(DateTime now) => LeftAt = now;

    internal void Rejoin(DateTime now)
    {
        LeftAt = null;
        MarkRead(now);
    }
}

public sealed record MessagePosted(Guid ConversationId, Guid MessageId, Guid SenderId, string Content, DateTime SentAt) : IDomainEvent;

public sealed record MessageEdited(Guid ConversationId, Guid MessageId, Guid SenderId, string Content, DateTime SentAt, DateTime EditedAt) : IDomainEvent;

public sealed record MessageDeleted(Guid ConversationId, Guid MessageId) : IDomainEvent;

/// <summary>A message in a conversation. Kept outside the conversation aggregate because history grows without limit.</summary>
public sealed class Message : Entity
{
    public const int ContentMaxLength = 4000;
    public const int MaxAttachments = 5;
    public static readonly TimeSpan EditWindow = TimeSpan.FromMinutes(15);

    private readonly List<MessageAttachment> _attachments = [];

    private Message() { }

    /// <summary>Removed (and their files deleted) when the message is deleted.</summary>
    public IReadOnlyCollection<MessageAttachment> Attachments => _attachments.AsReadOnly();

    public Guid ConversationId { get; private set; }
    public Guid SenderId { get; private set; }

    /// <summary>Null once the message is deleted.</summary>
    public string? Content { get; private set; }
    public DateTime SentAt { get; private set; }
    public DateTime? EditedAt { get; private set; }
    public DateTime? DeletedAt { get; private set; }

    public bool IsDeleted => DeletedAt is not null;

    internal static Message Create(Conversation conversation, Guid senderId, string content, DateTime now, IReadOnlyList<UploadedFile> files)
    {
        var message = new Message { ConversationId = conversation.Id, SenderId = senderId, Content = content, SentAt = now };
        foreach (var file in files)
            message._attachments.Add(MessageAttachment.Create(message, conversation.ProjectId, file));

        message.Raise(new MessagePosted(conversation.Id, message.Id, senderId, content, now));
        return message;
    }

    /// <summary>Author only, within <see cref="EditWindow"/>. The caller has checked the author can still post.</summary>
    public Result Edit(Guid userId, string content, DateTime now)
    {
        var allowed = CheckAuthor(userId, now);
        if (allowed.IsFailure)
            return allowed;

        Content = content.Trim();
        EditedAt = now;
        Raise(new MessageEdited(ConversationId, Id, SenderId, Content, SentAt, now));
        return Result.Success();
    }

    /// <summary>
    /// Author only, within <see cref="EditWindow"/>. Removes the attachments: the handler deletes their files
    /// (the storage keys of the attachments loaded before the call).
    /// </summary>
    public Result Delete(Guid userId, DateTime now)
    {
        var allowed = CheckAuthor(userId, now);
        if (allowed.IsFailure)
            return allowed;

        Content = null;
        DeletedAt = now;
        _attachments.Clear();
        Raise(new MessageDeleted(ConversationId, Id));
        return Result.Success();
    }

    /// <summary>
    /// An admin removes the message after a report (no author or time check). Like <see cref="Delete"/>, it clears the
    /// attachments; the handler deletes their files. Removing a deleted message changes nothing.
    /// </summary>
    public void Remove(DateTime now)
    {
        if (IsDeleted)
            return;

        Content = null;
        DeletedAt = now;
        _attachments.Clear();
        Raise(new MessageDeleted(ConversationId, Id));
    }

    private Result CheckAuthor(Guid userId, DateTime now)
    {
        if (SenderId != userId)
            return MessagingErrors.NotYourMessage;

        if (IsDeleted)
            return MessagingErrors.MessageDeleted;

        if (now - SentAt > EditWindow)
            return MessagingErrors.EditWindowClosed;

        return Result.Success();
    }
}

/// <summary>
/// A file sent with a message. Readable by whoever can read the message. Files sent in a project's channels count toward
/// the project's storage (<see cref="ProjectId"/>); the others toward the sender's personal storage.
/// </summary>
public sealed class MessageAttachment : Entity
{
    private MessageAttachment() { }

    public Guid MessageId { get; private set; }
    public Guid ConversationId { get; private set; }

    /// <summary>The project of the conversation (#general or a channel); null for direct and team conversations.</summary>
    public Guid? ProjectId { get; private set; }

    public Guid UploadedById { get; private set; }
    public string StorageKey { get; private set; } = string.Empty;
    public string FileName { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public long SizeBytes { get; private set; }
    public DateTime CreatedAt { get; private set; }

    internal static MessageAttachment Create(Message message, Guid? projectId, UploadedFile file) => new()
    {
        MessageId = message.Id,
        ConversationId = message.ConversationId,
        ProjectId = projectId,
        UploadedById = message.SenderId,
        StorageKey = file.StorageKey,
        FileName = file.FileName,
        ContentType = file.ContentType,
        SizeBytes = file.SizeBytes,
        CreatedAt = message.SentAt
    };
}
