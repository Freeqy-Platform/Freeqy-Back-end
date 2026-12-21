using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Admin;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Users;

/// <summary>Admin: blocks an account. It can't sign in or refresh, and every session is revoked.</summary>
public sealed record BlockUserCommand(Guid UserId, string Reason) : ICommand;

internal sealed class BlockUserCommandValidator : AbstractValidator<BlockUserCommand>
{
    public BlockUserCommandValidator() => RuleFor(x => x.Reason).NotEmpty().MaximumLength(500);
}

public sealed class BlockUserCommandHandler(
    IApplicationDbContext db,
    UserManager<User> userManager,
    ICurrentUser currentUser,
    IEmailService emailService,
    TimeProvider timeProvider,
    ILogger<BlockUserCommandHandler> logger) : ICommandHandler<BlockUserCommand>
{
    public async ValueTask<Result> Handle(BlockUserCommand command, CancellationToken cancellationToken)
    {
        if (command.UserId == currentUser.Id)
            return UserErrors.CannotBlockSelf;

        var user = await db.Users.Include(u => u.RefreshTokens).FirstOrDefaultAsync(u => u.Id == command.UserId, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        if (await userManager.IsInRoleAsync(user, Roles.Admin))
            return UserErrors.CannotBlockAdmin;

        var wasBlocked = user.IsBlocked;
        user.Block(command.Reason, timeProvider.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(cancellationToken);

        // Only the first block is announced (blocking again just updates the reason)
        if (!wasBlocked)
            await emailService.SendAccountBlockedEmailAsync(user, user.BlockReason ?? command.Reason, logger, cancellationToken);

        return Result.Success();
    }
}

public sealed record UnblockUserCommand(Guid UserId) : ICommand;

public sealed class UnblockUserCommandHandler(IApplicationDbContext db) : ICommandHandler<UnblockUserCommand>
{
    public async ValueTask<Result> Handle(UnblockUserCommand command, CancellationToken cancellationToken)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == command.UserId, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        user.Unblock();
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
