using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Moderation;

/// <summary>A user the caller blocked. Never the email or phone number.</summary>
public sealed record BlockedUserResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, DateTime BlockedAt);

/// <summary>
/// The caller blocks a user (confirmed, not blocked by an admin). Idempotent: blocking again changes nothing. Pending
/// invitations, join requests and endorsements between them are cleaned up by <see cref="UserBlockedHandler"/>.
/// </summary>
public sealed record BlockMemberCommand(Guid UserId) : ICommand;

internal sealed class BlockMemberCommandValidator : AbstractValidator<BlockMemberCommand>
{
    public BlockMemberCommandValidator() => RuleFor(x => x.UserId).NotEmpty();
}

public sealed class BlockMemberCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<BlockMemberCommand>
{
    public async ValueTask<Result> Handle(BlockMemberCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (command.UserId == userId)
            return UserBlockErrors.CannotBlockSelf;

        if (!await db.Users.AnyAsync(u => u.Id == command.UserId && u.EmailConfirmed && u.BlockedAt == null, cancellationToken))
            return UserErrors.NotFound;

        if (await db.UserBlocks.AnyAsync(b => b.BlockerId == userId && b.BlockedId == command.UserId, cancellationToken))
            return Result.Success();

        if (await db.UserBlocks.CountAsync(b => b.BlockerId == userId, cancellationToken) >= UserBlock.MaxPerUser)
            return UserBlockErrors.TooMany;

        var block = UserBlock.Create(userId, command.UserId, timeProvider.GetUtcNow().UtcDateTime);
        if (block.IsFailure)
            return block.Error;

        db.UserBlocks.Add(block.Value);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two requests raced: if the other one won, that is what the caller wanted
            db.UserBlocks.Entry(block.Value).State = EntityState.Detached;
            if (!await db.UserBlocks.AsNoTracking().AnyAsync(b => b.BlockerId == userId && b.BlockedId == command.UserId, cancellationToken))
                throw;
        }

        return Result.Success();
    }
}

/// <summary>Lifts a block the caller made. Idempotent: not blocked is fine. Nothing cancelled earlier comes back.</summary>
public sealed record UnblockMemberCommand(Guid UserId) : ICommand;

internal sealed class UnblockMemberCommandValidator : AbstractValidator<UnblockMemberCommand>
{
    public UnblockMemberCommandValidator() => RuleFor(x => x.UserId).NotEmpty();
}

public sealed class UnblockMemberCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<UnblockMemberCommand>
{
    public async ValueTask<Result> Handle(UnblockMemberCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var block = await db.UserBlocks.FirstOrDefaultAsync(b => b.BlockerId == userId && b.BlockedId == command.UserId, cancellationToken);
        if (block is null)
            return Result.Success();

        db.UserBlocks.Remove(block);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request removed it first: the outcome is the same
        }

        return Result.Success();
    }
}

/// <summary>The users the caller blocked (not those who blocked them), newest first.</summary>
public sealed record ListBlockedUsersQuery(int Page = 1, int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<BlockedUserResponse>>;

internal sealed class ListBlockedUsersQueryValidator : AbstractValidator<ListBlockedUsersQuery>
{
    public ListBlockedUsersQueryValidator() => this.ValidPaging(x => x.Page, x => x.PageSize);
}

public sealed class ListBlockedUsersQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListBlockedUsersQuery, PagedResponse<BlockedUserResponse>>
{
    public async ValueTask<Result<PagedResponse<BlockedUserResponse>>> Handle(ListBlockedUsersQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        return await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == userId)
            .Join(db.Users, b => b.BlockedId, u => u.Id, (b, u) => new { b, u })
            .OrderByDescending(x => x.b.CreatedAt).ThenBy(x => x.b.Id)
            .Select(x => new BlockedUserResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl, x.b.CreatedAt))
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
