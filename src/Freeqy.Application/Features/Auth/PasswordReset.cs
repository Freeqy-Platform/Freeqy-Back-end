using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Auth;

/// <summary>
/// Always succeeds, so the endpoint can't be used to find out which emails are registered.
/// </summary>
public sealed record ForgotPasswordCommand(string Email) : ICommand;

internal sealed class ForgotPasswordCommandValidator : AbstractValidator<ForgotPasswordCommand>
{
    public ForgotPasswordCommandValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
    }
}

public sealed class ForgotPasswordCommandHandler(UserManager<User> userManager, IEmailService emailService)
    : ICommandHandler<ForgotPasswordCommand>
{
    public async ValueTask<Result> Handle(ForgotPasswordCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(command.Email);
        if (user is null || !user.EmailConfirmed || user.IsBlocked)
            return Result.Success();

        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        await emailService.SendPasswordResetAsync(user, IdentityCodes.Encode(token), cancellationToken);

        return Result.Success();
    }
}

public sealed record ResetPasswordCommand(Guid UserId, string Code, string NewPassword) : ICommand;

internal sealed class ResetPasswordCommandValidator : AbstractValidator<ResetPasswordCommand>
{
    public ResetPasswordCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Code).NotEmpty();
        RuleFor(x => x.NewPassword).StrongPassword();
    }
}

public sealed class ResetPasswordCommandHandler(
    UserManager<User> userManager,
    IApplicationDbContext dbContext,
    IEmailService emailService,
    TimeProvider timeProvider,
    ILogger<ResetPasswordCommandHandler> logger) : ICommandHandler<ResetPasswordCommand>
{
    public async ValueTask<Result> Handle(ResetPasswordCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(command.UserId.ToString());
        if (user is null || !user.EmailConfirmed)
            return UserErrors.InvalidToken;

        var token = IdentityCodes.Decode(command.Code);
        if (token is null)
            return UserErrors.InvalidToken;

        var result = await userManager.ResetPasswordAsync(user, token, command.NewPassword);
        if (!result.Succeeded)
        {
            return result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken))
                ? UserErrors.InvalidToken
                : result.ToValidationError();
        }

        // A password reset signs the user out of every device
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await dbContext.RefreshTokens
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

        // An email failure never fails the reset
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
