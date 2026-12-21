using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Common;
using Freeqy.Domain.Messaging;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Messaging;

// ---------- List mine ----------

/// <summary>The caller's conversations (including read-only ones they left), most recent activity first.</summary>
public sealed record ListConversationsQuery(ConversationType? Type = null, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<ConversationSummaryResponse>>;

internal sealed class ListConversationsQueryValidator : AbstractValidator<ListConversationsQuery>
{
    public ListConversationsQueryValidator()
    {
        RuleFor(x => x.Type).IsInEnum();
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

internal sealed record ConversationRow(
    Guid Id,
    ConversationType Type,
    Guid? TeamId,
    Guid? ProjectId,
    string? Name,
    bool IsPrivate,
    DateTime? ArchivedAt,
    DateTime? LastMessageAt,
    DateTime LastReadAt,
    DateTime? LeftAt,
    int UnreadCount,
    MessageResponse? LastMessage);

public sealed class ListConversationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListConversationsQuery, PagedResponse<ConversationSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<ConversationSummaryResponse>>> Handle(
        ListConversationsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        var mine =
            from p in db.ConversationParticipants
            where p.UserId == userId
            join c in db.Conversations on p.ConversationId equals c.Id
            select new { p, c };

        if (query.Type is { } type)
            mine = mine.Where(x => x.c.Type == type);

        // People who left only see (and count) messages up to the time they left
        var page = await mine
            .OrderByDescending(x => x.c.LastMessageAt ?? x.c.CreatedAt)
            .Select(x => new ConversationRow(
                x.c.Id, x.c.Type, x.c.TeamId, x.c.ProjectId, x.c.Name, x.c.IsPrivate, x.c.ArchivedAt, x.c.LastMessageAt,
                x.p.LastReadAt, x.p.LeftAt,
                db.Messages.Count(m => m.ConversationId == x.c.Id && m.SenderId != userId && m.DeletedAt == null &&
                                       m.SentAt > x.p.LastReadAt && (x.p.LeftAt == null || m.SentAt <= x.p.LeftAt)),
                db.Messages
                    .Where(m => m.ConversationId == x.c.Id && (x.p.LeftAt == null || m.SentAt <= x.p.LeftAt))
                    .OrderByDescending(m => m.SentAt)
                    .Select(m => new MessageResponse(m.Id, m.ConversationId, m.SenderId, m.Content, m.SentAt, m.EditedAt, m.DeletedAt != null, null))
                    .FirstOrDefault()))
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);

        var titles = await db.TitlesAsync(
            page.Items.Select(r => (r.Id, r.Type, r.TeamId, r.ProjectId, r.Name)).ToList(), userId, cancellationToken);

        // A DM with a user blocked either way is read-only while the block lasts
        var blocked = await db.BlockedAmongAsync(
            userId, titles.Values.Where(t => t.OtherUser is not null).Select(t => t.OtherUser!.UserId).Distinct().ToList(), cancellationToken);

        var items = page.Items.Select(r => new ConversationSummaryResponse(
                r.Id,
                r.Type,
                titles[r.Id].Title,
                r.TeamId,
                r.ProjectId,
                r.IsPrivate,
                r.ArchivedAt != null,
                r.LeftAt == null && r.ArchivedAt == null &&
                !(r.Type == ConversationType.Direct && titles[r.Id].OtherUser is { } other && blocked.Contains(other.UserId)),
                titles[r.Id].OtherUser,
                r.LastMessage,
                r.UnreadCount,
                r.LastReadAt,
                r.LastMessageAt))
            .ToList();

        return new PagedResponse<ConversationSummaryResponse>(items, page.Page, page.PageSize, page.TotalCount);
    }
}

// ---------- Get one ----------

public sealed record GetConversationQuery(Guid ConversationId) : IQuery<ConversationDetailsResponse>;

public sealed class GetConversationQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetConversationQuery, ConversationDetailsResponse>
{
    public async ValueTask<Result<ConversationDetailsResponse>> Handle(GetConversationQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var conversation = await db.LoadForUserAsync(query.ConversationId, userId, cancellationToken);
        if (conversation is null || !conversation.CanRead(userId))
            return MessagingErrors.NotFound;

        return await db.DetailsAsync(conversation, userId, cancellationToken);
    }
}

// ---------- Start a DM ----------

/// <summary>Returns the caller's DM with the user, creating it the first time. 404 when the two are blocked either way.</summary>
public sealed record StartDirectConversationCommand(Guid UserId) : ICommand<Guid>;

internal sealed class StartDirectConversationCommandValidator : AbstractValidator<StartDirectConversationCommand>
{
    public StartDirectConversationCommandValidator() => RuleFor(x => x.UserId).NotEmpty();
}

public sealed class StartDirectConversationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<StartDirectConversationCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(StartDirectConversationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (userId == command.UserId)
            return MessagingErrors.CannotMessageYourself;

        // A user blocked either way looks like a user that doesn't exist
        if (await db.IsBlockedBetweenAsync(userId, command.UserId, cancellationToken))
            return MessagingErrors.UserNotFound;

        var key = Conversation.DirectKeyFor(userId, command.UserId);
        var existing = await db.Conversations.Where(c => c.DirectKey == key).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken);
        if (existing is { } id)
            return id;

        if (!await db.Users.AnyAsync(u => u.Id == command.UserId && u.EmailConfirmed && u.BlockedAt == null, cancellationToken))
            return MessagingErrors.UserNotFound;

        var started = Conversation.StartDirect(userId, command.UserId, timeProvider.GetUtcNow().UtcDateTime);
        if (started.IsFailure)
            return started.Error;

        db.Conversations.Add(started.Value);
        await db.SaveChangesAsync(cancellationToken);
        return started.Value.Id;
    }
}

// ---------- Mark read ----------

/// <summary>Moves the caller's read marker to now. Replaces per-message read receipts.</summary>
public sealed record MarkConversationReadCommand(Guid ConversationId) : ICommand;

public sealed class MarkConversationReadCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<MarkConversationReadCommand>
{
    public async ValueTask<Result> Handle(MarkConversationReadCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var conversation = await db.LoadForUserAsync(command.ConversationId, userId, cancellationToken);
        if (conversation is null)
            return MessagingErrors.NotFound;

        var read = conversation.MarkRead(userId, timeProvider.GetUtcNow().UtcDateTime);
        if (read.IsFailure)
            return read.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Team conversation ----------

/// <summary>
/// The team's conversation, for its members. Private teams answer 404 to outsiders, public ones 403.
/// Also repairs the participant list if it drifted (for example a sync that failed after a membership change).
/// </summary>
public sealed record GetTeamConversationQuery(Guid TeamId) : IQuery<ConversationDetailsResponse>;

public sealed class GetTeamConversationQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<GetTeamConversationQuery, ConversationDetailsResponse>
{
    public async ValueTask<Result<ConversationDetailsResponse>> Handle(GetTeamConversationQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(query.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        if (!team.IsMember(userId))
            return TeamErrors.NotAllowed.HideFrom(team, userId);

        await db.SyncTeamConversationAsync(team.Id, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var conversation = await db.Conversations
            .Include(c => c.Participants.Where(p => p.UserId == userId))
            .FirstAsync(c => c.Type == ConversationType.Team && c.TeamId == team.Id, cancellationToken);

        return await db.DetailsAsync(conversation, userId, cancellationToken);
    }
}

// ---------- Hub access ----------

/// <summary>
/// Used by the chat hub: may the user join the conversation's realtime group (active participant only)? With
/// <paramref name="ToWrite"/> (typing), a DM made read-only by a block between the two also says no.
/// </summary>
public sealed record CanJoinConversationQuery(Guid ConversationId, Guid UserId, bool ToWrite = false) : IQuery<bool>;

public sealed class CanJoinConversationQueryHandler(IApplicationDbContext db) : IQueryHandler<CanJoinConversationQuery, bool>
{
    public async ValueTask<Result<bool>> Handle(CanJoinConversationQuery query, CancellationToken cancellationToken)
    {
        var participant = await db.ConversationParticipants.AnyAsync(
            p => p.ConversationId == query.ConversationId && p.UserId == query.UserId && p.LeftAt == null, cancellationToken);
        if (!participant || !query.ToWrite)
            return participant;

        // Group conversations aren't affected by blocks
        var isDirect = await db.Conversations.AnyAsync(
            c => c.Id == query.ConversationId && c.Type == ConversationType.Direct, cancellationToken);
        return !isDirect || !await db.IsDirectBlockedAsync(query.ConversationId, query.UserId, cancellationToken);
    }
}
