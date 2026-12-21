using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Auth;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Users;

// ---------- Username ----------

public sealed record ChangeUserNameCommand(string UserName) : ICommand;

internal sealed class ChangeUserNameCommandValidator : AbstractValidator<ChangeUserNameCommand>
{
    public ChangeUserNameCommandValidator() => RuleFor(x => x.UserName).ValidUserName();
}

public sealed class ChangeUserNameCommandHandler(UserManager<User> userManager, ICurrentUser currentUser)
    : ICommandHandler<ChangeUserNameCommand>
{
    public async ValueTask<Result> Handle(ChangeUserNameCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(currentUser.Id!.Value.ToString());
        if (user is null)
            return UserErrors.NotFound;

        var userName = command.UserName.Trim();
        if (string.Equals(user.UserName, userName, StringComparison.Ordinal))
            return Result.Success();

        var owner = await userManager.FindByNameAsync(userName);
        if (owner is not null && owner.Id != user.Id)
            return UserErrors.DuplicateUserName;

        var result = await userManager.SetUserNameAsync(user, userName);
        return result.Succeeded ? Result.Success() : result.ToValidationError();
    }
}

// ---------- Password ----------

/// <summary>Changes the password and signs the user out of every device (all refresh tokens revoked).</summary>
public sealed record ChangePasswordCommand(string CurrentPassword, string NewPassword) : ICommand;

internal sealed class ChangePasswordCommandValidator : AbstractValidator<ChangePasswordCommand>
{
    public ChangePasswordCommandValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty();
        RuleFor(x => x.NewPassword).StrongPassword()
            .NotEqual(x => x.CurrentPassword).WithMessage("The new password must be different.");
    }
}

public sealed class ChangePasswordCommandHandler(
    UserManager<User> userManager,
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IEmailService emailService,
    TimeProvider timeProvider,
    ILogger<ChangePasswordCommandHandler> logger) : ICommandHandler<ChangePasswordCommand>
{
    public async ValueTask<Result> Handle(ChangePasswordCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(currentUser.Id!.Value.ToString());
        if (user is null)
            return UserErrors.NotFound;

        var result = await userManager.ChangePasswordAsync(user, command.CurrentPassword, command.NewPassword);
        if (!result.Succeeded)
        {
            return result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch))
                ? UserErrors.InvalidPassword
                : result.ToValidationError();
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        await db.RefreshTokens
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

        // An email failure never fails the change
        try
        {
            await emailService.SendPasswordChangedAsync(user, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not send the password-changed email to user {UserId}", user.Id);
        }

        return Result.Success();
    }
}
