using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Files;
using Freeqy.Domain.Common;
using Freeqy.Domain.Files;
using Freeqy.Domain.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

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

public sealed class ListMessagesQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, IFileStorage storage, TimeProvider timeProvider)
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
            .Select(m => new MessageResponse(m.Id, m.ConversationId, m.SenderId, m.Content, m.SentAt, m.EditedAt, m.DeletedAt != null, null))
            .ToListAsync(cancellationToken);

        var hasMore = newestFirst.Count > query.Limit;
        var page = newestFirst.Take(query.Limit).Reverse().ToList();
        var attachments = await db.AttachmentsOfAsync(
            page.Where(m => !m.IsDeleted).Select(m => m.Id).ToList(), storage, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        var items = page.Select(m => m with { Attachments = attachments.GetValueOrDefault(m.Id) ?? [] }).ToList();

        return new MessagesPageResponse(items, hasMore ? items[0].SentAt : null);
    }
}

// ---------- Send ----------

public sealed record SendMessageCommand(Guid ConversationId, string Content) : ICommand<MessageResponse>;

internal sealed class SendMessageCommandValidator : AbstractValidator<SendMessageCommand>
{
    public SendMessageCommandValidator() => RuleFor(x => x.Content).MessageContent();
}

public sealed class SendMessageCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, IFileStorage storage, TimeProvider timeProvider)
    : ICommandHandler<SendMessageCommand, MessageResponse>
{
    public async ValueTask<Result<MessageResponse>> Handle(SendMessageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var conversation = await db.LoadForUserAsync(command.ConversationId, userId, cancellationToken);
        if (conversation is null)
            return MessagingErrors.NotFound;

        var writable = await db.CheckCanWriteAsync(conversation, userId, cancellationToken);
        if (writable.IsFailure)
            return writable.Error;

        var posted = conversation.Post(userId, command.Content, timeProvider.GetUtcNow().UtcDateTime);
        if (posted.IsFailure)
            return posted.Error;

        db.Messages.Add(posted.Value);
        await db.SaveChangesAsync(cancellationToken);
        return posted.Value.ToResponse(storage, timeProvider.GetUtcNow().UtcDateTime);
    }
}

/// <summary>
/// A message with 1 to 5 files (the text may be empty). Files sent in a project's #general or channels count toward the
/// project's storage; files in direct and team conversations toward the sender's.
/// </summary>
public sealed record SendMessageWithFilesCommand(Guid ConversationId, string? Content, IReadOnlyList<FileUpload> Files) : ICommand<MessageResponse>;

internal sealed class SendMessageWithFilesCommandValidator : AbstractValidator<SendMessageWithFilesCommand>
{
    public SendMessageWithFilesCommandValidator()
    {
        RuleFor(x => x.Content).MaximumLength(Message.ContentMaxLength);
        RuleFor(x => x.Files).NotNull()
            .Must(f => f is { Count: > 0 and <= Message.MaxAttachments })
            .WithMessage($"Attach 1 to {Message.MaxAttachments} files.");
        RuleForEach(x => x.Files).ValidUpload();
    }
}

public sealed class SendMessageWithFilesCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage storage,
    TimeProvider timeProvider,
    ILogger<SendMessageWithFilesCommandHandler> logger) : ICommandHandler<SendMessageWithFilesCommand, MessageResponse>
{
    public async ValueTask<Result<MessageResponse>> Handle(SendMessageWithFilesCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var conversation = await db.LoadForUserAsync(command.ConversationId, userId, cancellationToken);
        if (conversation is null)
            return MessagingErrors.NotFound;

        // Everything that can refuse the files is checked before they're stored
        var writable = await db.CheckCanWriteAsync(conversation, userId, cancellationToken);
        if (writable.IsFailure)
            return writable.Error;

        var newBytes = command.Files.Sum(f => f.Length);
        var full = conversation.ProjectId is { } projectId
            ? FileLimits.CheckQuota(await db.ProjectStorageUsedAsync(projectId, cancellationToken), newBytes, FileLimits.MaxProjectBytes, FileErrors.ProjectStorageFull)
            : FileLimits.CheckQuota(await db.PersonalStorageUsedAsync(userId, cancellationToken), newBytes, FileLimits.MaxPersonalBytes, FileErrors.PersonalStorageFull);
        if (full is not null)
            return full;

        var checkedFiles = await FileUploads.CheckAsync(command.Files, cancellationToken);
        if (checkedFiles.IsFailure)
            return checkedFiles.Error;

        var stored = await storage.StoreAsync(checkedFiles.Value, $"conversations/{conversation.Id}", logger, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var posted = conversation.Post(userId, command.Content ?? string.Empty, now, stored);
        if (posted.IsFailure)
        {
            await storage.DeleteQuietlyAsync(stored.Select(f => f.StorageKey), logger, CancellationToken.None);
            return posted.Error;
        }

        db.Messages.Add(posted.Value);
        await db.SaveOrDiscardAsync(storage, stored, logger, cancellationToken);
        return posted.Value.ToResponse(storage, now);
    }
}

// ---------- Edit / delete ----------

/// <summary>Author only, within 15 minutes, while they can still post in the conversation.</summary>
public sealed record EditMessageCommand(Guid ConversationId, Guid MessageId, string Content) : ICommand<MessageResponse>;

internal sealed class EditMessageCommandValidator : AbstractValidator<EditMessageCommand>
{
    public EditMessageCommandValidator() => RuleFor(x => x.Content).MessageContent();
}

public sealed class EditMessageCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, IFileStorage storage, TimeProvider timeProvider)
    : ICommandHandler<EditMessageCommand, MessageResponse>
{
    public async ValueTask<Result<MessageResponse>> Handle(EditMessageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var found = await db.LoadWritableMessageAsync(command.ConversationId, command.MessageId, userId, cancellationToken);
        if (found.IsFailure)
            return found.Error;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var edited = found.Value.Edit(userId, command.Content, now);
        if (edited.IsFailure)
            return edited.Error;

        await db.SaveChangesAsync(cancellationToken);
        return found.Value.ToResponse(storage, now);
    }
}

/// <summary>Author only, within 15 minutes. Its files are deleted from storage. Also allowed in a DM made read-only by a block.</summary>
public sealed record DeleteMessageCommand(Guid ConversationId, Guid MessageId) : ICommand;

public sealed class DeleteMessageCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage storage,
    TimeProvider timeProvider,
    ILogger<DeleteMessageCommandHandler> logger) : ICommandHandler<DeleteMessageCommand>
{
    public async ValueTask<Result> Handle(DeleteMessageCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var found = await db.LoadWritableMessageAsync(command.ConversationId, command.MessageId, userId, cancellationToken, ignoreBlocks: true);
        if (found.IsFailure)
            return found.Error;

        var keys = found.Value.Attachments.Select(a => a.StorageKey).ToList();
        var deleted = found.Value.Delete(userId, timeProvider.GetUtcNow().UtcDateTime);
        if (deleted.IsFailure)
            return deleted.Error;

        await db.SaveChangesAsync(cancellationToken);
        await storage.DeleteQuietlyAsync(keys, logger, cancellationToken);
        return Result.Success();
    }
}

internal static class MessageQueries
{
    /// <summary>
    /// The message, if the caller can read the conversation (else 404) and can still post in it (else 403).
    /// Messages a participant who left can't see count as not found. A DM between blocked users is read-only (403)
    /// unless <paramref name="ignoreBlocks"/>.
    /// </summary>
    public static async Task<Result<Message>> LoadWritableMessageAsync(
        this IApplicationDbContext db, Guid conversationId, Guid messageId, Guid userId, CancellationToken cancellationToken,
        bool ignoreBlocks = false)
    {
        var conversation = await db.LoadForUserAsync(conversationId, userId, cancellationToken);
        if (conversation is null || !conversation.CanRead(userId))
            return MessagingErrors.NotFound;

        var message = await db.Messages
            .Include(m => m.Attachments)
            .FirstOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId, cancellationToken);
        var leftAt = conversation.ParticipantOf(userId)!.LeftAt;
        if (message is null || leftAt is not null && message.SentAt > leftAt)
            return MessagingErrors.MessageNotFound;

        var writable = ignoreBlocks ? conversation.CheckCanWrite(userId) : await db.CheckCanWriteAsync(conversation, userId, cancellationToken);
        if (writable.IsFailure)
            return writable.Error;

        return message;
    }
}
