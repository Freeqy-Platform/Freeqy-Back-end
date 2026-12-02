using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Common;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Messaging;

// ---------- List ----------

/// <summary>
/// The project's #general and channels, for project participants. Private channels show to their members, and to
/// Owners/Leads (who manage them) with IsMember false. Also repairs the participant lists if they drifted.
/// </summary>
public sealed record ListProjectChannelsQuery(Guid ProjectId) : IQuery<IReadOnlyList<ChannelResponse>>;

public sealed class ListProjectChannelsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListProjectChannelsQuery, IReadOnlyList<ChannelResponse>>
{
    public async ValueTask<Result<IReadOnlyList<ChannelResponse>>> Handle(ListProjectChannelsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await db.LoadProjectAsync(query.ProjectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (access.Actor.Role is null)
            return ProjectErrors.NotAllowed.HideFrom(access);

        await db.SyncProjectConversationsAsync(query.ProjectId, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var conversations = await db.Conversations
            .AsNoTracking()
            .Where(c => c.ProjectId == query.ProjectId)
            .Include(c => c.Participants.Where(p => p.UserId == userId))
            .ToListAsync(cancellationToken);

        var ids = conversations.Select(c => c.Id).ToList();
        var unread = await db.Messages
            .Where(m => ids.Contains(m.ConversationId) && m.SenderId != userId && m.DeletedAt == null)
            .Join(db.ConversationParticipants.Where(p => p.UserId == userId), m => m.ConversationId, p => p.ConversationId, (m, p) => new { m, p })
            .Where(x => x.m.SentAt > x.p.LastReadAt && (x.p.LeftAt == null || x.m.SentAt <= x.p.LeftAt))
            .GroupBy(x => x.m.ConversationId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        IReadOnlyList<ChannelResponse> channels = conversations
            .Where(c => c.CanRead(userId) || c.IsPrivate && access.Actor.CanManage)
            .OrderBy(c => c.Type == ConversationType.Project ? 0 : 1)
            .ThenBy(c => c.IsArchived)
            .ThenBy(c => c.Name)
            .Select(c => new ChannelResponse(
                c.Id,
                c.Name ?? Conversation.GeneralChannelName,
                c.Description,
                c.Type == ConversationType.Project,
                c.IsPrivate,
                c.IsArchived,
                c.CanRead(userId),
                c.CheckCanWrite(userId).IsSuccess,
                unread.GetValueOrDefault(c.Id)))
            .ToList();

        return Result.Success(channels);
    }
}

// ---------- Create ----------

/// <param name="MemberIds">Private channels only: project participants to add (the creator is always added).</param>
public sealed record CreateChannelCommand(Guid ProjectId, string Name, string? Description, bool IsPrivate, IReadOnlyCollection<Guid>? MemberIds)
    : ICommand<Guid>;

internal sealed class CreateChannelCommandValidator : AbstractValidator<CreateChannelCommand>
{
    public CreateChannelCommandValidator()
    {
        RuleFor(x => x.Name).ChannelName();
        RuleFor(x => x.Description).MaximumLength(Conversation.ChannelDescriptionMaxLength);
        RuleFor(x => x.MemberIds).Must(ids => ids is null || ids.Count <= Project.MaxMembers + 10)
            .WithMessage("Too many members.");
    }
}

public sealed class CreateChannelCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CreateChannelCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateChannelCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await db.LoadProjectAsync(command.ProjectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (access.Actor.Role is null)
            return ProjectErrors.NotAllowed.HideFrom(access);

        if (!access.Actor.CanManage)
            return MessagingErrors.ChannelNotAllowed;

        var liveChannels = db.Conversations.Where(c => c.ProjectId == command.ProjectId && c.Type == ConversationType.Channel && c.ArchivedAt == null);
        if (await liveChannels.CountAsync(cancellationToken) >= Conversation.MaxChannelsPerProject)
            return MessagingErrors.TooManyChannels;

        if (await db.ChannelNameTakenAsync(command.ProjectId, command.Name, exceptId: null, cancellationToken))
            return MessagingErrors.DuplicateChannelName;

        var created = Conversation.CreateChannel(
            access.Actor,
            command.ProjectId,
            command.Name,
            command.Description,
            command.IsPrivate,
            ConversationQueries.ProjectParticipants(access.Project, access.Team),
            command.MemberIds ?? [],
            timeProvider.GetUtcNow().UtcDateTime);
        if (created.IsFailure)
            return created.Error;

        db.Conversations.Add(created.Value);
        await db.SaveChangesAsync(cancellationToken);
        return created.Value.Id;
    }
}

// ---------- Update / archive ----------

public sealed record UpdateChannelCommand(Guid ProjectId, Guid ChannelId, string Name, string? Description) : ICommand;

internal sealed class UpdateChannelCommandValidator : AbstractValidator<UpdateChannelCommand>
{
    public UpdateChannelCommandValidator()
    {
        RuleFor(x => x.Name).ChannelName();
        RuleFor(x => x.Description).MaximumLength(Conversation.ChannelDescriptionMaxLength);
    }
}

public sealed class UpdateChannelCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateChannelCommand>
{
    public async ValueTask<Result> Handle(UpdateChannelCommand command, CancellationToken cancellationToken)
    {
        var found = await db.LoadChannelAsync(command.ProjectId, command.ChannelId, currentUser.Id!.Value, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var (access, channel) = found.Value;
        if (await db.ChannelNameTakenAsync(command.ProjectId, command.Name, exceptId: channel.Id, cancellationToken))
            return MessagingErrors.DuplicateChannelName;

        var updated = channel.UpdateChannel(access.Actor, command.Name, command.Description);
        if (updated.IsFailure)
            return updated.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Owner/Lead: the channel becomes read-only and frees its name.</summary>
public sealed record ArchiveChannelCommand(Guid ProjectId, Guid ChannelId) : ICommand;

public sealed class ArchiveChannelCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<ArchiveChannelCommand>
{
    public async ValueTask<Result> Handle(ArchiveChannelCommand command, CancellationToken cancellationToken)
    {
        var found = await db.LoadChannelAsync(command.ProjectId, command.ChannelId, currentUser.Id!.Value, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var (access, channel) = found.Value;
        var archived = channel.ArchiveChannel(access.Actor, timeProvider.GetUtcNow().UtcDateTime);
        if (archived.IsFailure)
            return archived.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Private channel members ----------

/// <summary>Owner/Lead add a project participant to a private channel.</summary>
public sealed record AddChannelMemberCommand(Guid ProjectId, Guid ChannelId, Guid UserId) : ICommand;

public sealed class AddChannelMemberCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AddChannelMemberCommand>
{
    public async ValueTask<Result> Handle(AddChannelMemberCommand command, CancellationToken cancellationToken)
    {
        var found = await db.LoadChannelAsync(command.ProjectId, command.ChannelId, currentUser.Id!.Value, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var (access, channel) = found.Value;
        var isParticipant = ConversationQueries.ProjectParticipants(access.Project, access.Team).Contains(command.UserId);
        var added = channel.AddChannelMember(access.Actor, command.UserId, isParticipant, timeProvider.GetUtcNow().UtcDateTime);
        if (added.IsFailure)
            return added.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Owner/Lead remove someone from a private channel; members can remove themselves. They keep read-only history.</summary>
public sealed record RemoveChannelMemberCommand(Guid ProjectId, Guid ChannelId, Guid UserId) : ICommand;

public sealed class RemoveChannelMemberCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<RemoveChannelMemberCommand>
{
    public async ValueTask<Result> Handle(RemoveChannelMemberCommand command, CancellationToken cancellationToken)
    {
        var found = await db.LoadChannelAsync(command.ProjectId, command.ChannelId, currentUser.Id!.Value, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var (access, channel) = found.Value;
        var removed = channel.RemoveChannelMember(access.Actor, command.UserId, timeProvider.GetUtcNow().UtcDateTime);
        if (removed.IsFailure)
            return removed.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal static class ChannelQueries
{
    /// <summary>
    /// A channel (with all participants) of a project the caller takes part in. Outsiders of a private project get 404,
    /// of a public one 403. A private channel is 404 to project participants who are neither in it nor Owner/Lead.
    /// </summary>
    public static async Task<Result<(ProjectAccess Access, Conversation Channel)>> LoadChannelAsync(
        this IApplicationDbContext db, Guid projectId, Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (access.Actor.Role is null)
            return ProjectErrors.NotAllowed.HideFrom(access);

        var channel = await db.Conversations
            .Include(c => c.Participants)
            .FirstOrDefaultAsync(c => c.Id == channelId && c.ProjectId == projectId && c.Type == ConversationType.Channel, cancellationToken);
        if (channel is null || channel.IsPrivate && !channel.CanRead(userId) && !access.Actor.CanManage)
            return MessagingErrors.NotAChannel;

        return (access, channel);
    }

    /// <summary>"general" is reserved for the project's main conversation; archived channels free their names.</summary>
    public static async Task<bool> ChannelNameTakenAsync(
        this IApplicationDbContext db, Guid projectId, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var normalized = Conversation.NormalizeChannelName(name);
        if (normalized == Conversation.NormalizeChannelName(Conversation.GeneralChannelName))
            return true;

        return await db.Conversations.AnyAsync(
            c => c.ProjectId == projectId && c.Type == ConversationType.Channel && c.ArchivedAt == null &&
                 c.NormalizedName == normalized && c.Id != exceptId,
            cancellationToken);
    }
}
