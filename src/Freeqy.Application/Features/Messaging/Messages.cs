using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Messaging;

// ---------- List ----------

/// <summary>
/// Messages, newest page first; each page is returned oldest first. Participants who left see the history
/// up to the time they left.
/// </summary>
public sealed record ListMessagesQuery(Guid ConversationId, DateTime? Before = null, int Limit = ListMessagesQuery.DefaultLimit)
    : IQuery<MessagesPageResponse>
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
}

internal sealed class ListMessagesQueryValidator : AbstractValidator<ListMessagesQuery>
{
    public ListMessagesQueryValidator() => RuleFor(x => x.Limit).InclusiveBetween(1, ListMessagesQuery.MaxLimit);
}

public sealed class ListMessagesQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMessagesQuery, MessagesPageResponse>
{
    public async ValueTask<Result<MessagesPageResponse>> Handle(ListMessagesQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var participant = await db.ConversationParticipants
            .FirstOrDefaultAsync(p => p.ConversationId == query.ConversationId && p.UserId == userId, cancellationToken);
        if (participant is null)
            return MessagingErrors.NotFound;

        var messages = db.Messages.Where(m => m.ConversationId == query.ConversationId);
        if (participant.LeftAt is { } leftAt)
            messages = messages.Where(m => m.SentAt <= leftAt);
        if (query.Before is { } before)
            messages = messages.Where(m => m.SentAt < before);

        var newestFirst = await messages
            .OrderByDescending(m => m.SentAt)
            .Take(query.Limit + 1)
            .Select(m => new MessageResponse(m.Id, m.ConversationId, m.SenderId, m.Content, m.SentAt, m.EditedAt, m.DeletedAt != null))
            .ToListAsync(cancellationToken);

        var hasMore = newestFirst.Count > query.Limit;
        var items = newestFirst.Take(query.Limit).Reverse().ToList();

        return new MessagesPageResponse(items, hasMore ? items[0].SentAt : null);
    }
}

// ---------- Send ----------

public sealed record SendMessageCommand(Guid ConversationId, string Content) : ICommand<MessageResponse>;

internal sealed class SendMessageCommandValidator : AbstractValidator<SendMessageCommand>
{
    public SendMessageCommandValidator() => RuleFor(x => x.Content).MessageContent();
}

public sealed class SendMessageCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<SendMessageCommand, MessageResponse>
{
    public async ValueTask<Result<MessageResponse>> Handle(SendMessageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var conversation = await db.LoadForUserAsync(command.ConversationId, userId, cancellationToken);
        if (conversation is null)
            return MessagingErrors.NotFound;

        var posted = conversation.Post(userId, command.Content, timeProvider.GetUtcNow().UtcDateTime);
        if (posted.IsFailure)
            return posted.Error;

        db.Messages.Add(posted.Value);
        await db.SaveChangesAsync(cancellationToken);
        return posted.Value.ToResponse();
    }
}

// ---------- Edit / delete ----------

/// <summary>Author only, within 15 minutes, while they can still post in the conversation.</summary>
public sealed record EditMessageCommand(Guid ConversationId, Guid MessageId, string Content) : ICommand<MessageResponse>;

internal sealed class EditMessageCommandValidator : AbstractValidator<EditMessageCommand>
{
    public EditMessageCommandValidator() => RuleFor(x => x.Content).MessageContent();
}

public sealed class EditMessageCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<EditMessageCommand, MessageResponse>
{
    public async ValueTask<Result<MessageResponse>> Handle(EditMessageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var found = await db.LoadWritableMessageAsync(command.ConversationId, command.MessageId, userId, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var edited = found.Value.Edit(userId, command.Content, timeProvider.GetUtcNow().UtcDateTime);
        if (edited.IsFailure)
            return edited.Error;

        await db.SaveChangesAsync(cancellationToken);
        return found.Value.ToResponse();
    }
}

public sealed record DeleteMessageCommand(Guid ConversationId, Guid MessageId) : ICommand;

public sealed class DeleteMessageCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<DeleteMessageCommand>
{
    public async ValueTask<Result> Handle(DeleteMessageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var found = await db.LoadWritableMessageAsync(command.ConversationId, command.MessageId, userId, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var deleted = found.Value.Delete(userId, timeProvider.GetUtcNow().UtcDateTime);
        if (deleted.IsFailure)
            return deleted.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal static class MessageQueries
{
    /// <summary>
    /// The message, if the caller can read the conversation (else 404) and can still post in it (else 403).
    /// Messages a participant who left can't see count as not found.
    /// </summary>
    public static async Task<Result<Message>> LoadWritableMessageAsync(
        this IApplicationDbContext db, Guid conversationId, Guid messageId, Guid userId, CancellationToken cancellationToken)
    {
        var conversation = await db.LoadForUserAsync(conversationId, userId, cancellationToken);
        if (conversation is null || !conversation.CanRead(userId))
            return MessagingErrors.NotFound;

        var message = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId, cancellationToken);
        var leftAt = conversation.ParticipantOf(userId)!.LeftAt;
        if (message is null || leftAt is not null && message.SentAt > leftAt)
            return MessagingErrors.MessageNotFound;

        var writable = conversation.CheckCanWrite(userId);
        if (writable.IsFailure)
            return writable.Error;

        return message;
    }
}
