using FluentValidation;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Auth;

public sealed record ConfirmEmailCommand(Guid UserId, string Code) : ICommand;

internal sealed class ConfirmEmailCommandValidator : AbstractValidator<ConfirmEmailCommand>
{
    public ConfirmEmailCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Code).NotEmpty();
    }
}

/// <summary>Confirms the email; the first (and only) successful confirmation sends the welcome email.</summary>
public sealed class ConfirmEmailCommandHandler(
    UserManager<User> userManager,
    IEmailService emailService,
    ILogger<ConfirmEmailCommandHandler> logger) : ICommandHandler<ConfirmEmailCommand>
{
    public async ValueTask<Result> Handle(ConfirmEmailCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(command.UserId.ToString());
        if (user is null)
            return UserErrors.InvalidToken;

        if (user.EmailConfirmed)
            return UserErrors.EmailAlreadyConfirmed;

        var token = IdentityCodes.Decode(command.Code);
        if (token is null)
            return UserErrors.InvalidToken;

        var result = await userManager.ConfirmEmailAsync(user, token);
        if (!result.Succeeded)
            return UserErrors.InvalidToken;

        // An email failure never fails the confirmation
        try
        {
            await emailService.SendWelcomeAsync(user, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not send the welcome email to user {UserId}", user.Id);
        }

        return Result.Success();
    }
}

/// <summary>
/// Always succeeds, so the endpoint can't be used to find out which emails are registered.
/// </summary>
public sealed record ResendEmailConfirmationCommand(string Email) : ICommand;

internal sealed class ResendEmailConfirmationCommandValidator : AbstractValidator<ResendEmailConfirmationCommand>
{
    public ResendEmailConfirmationCommandValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
    }
}

public sealed class ResendEmailConfirmationCommandHandler(UserManager<User> userManager, IEmailService emailService)
    : ICommandHandler<ResendEmailConfirmationCommand>
{
    public async ValueTask<Result> Handle(ResendEmailConfirmationCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByEmailAsync(command.Email);
        if (user is null || user.EmailConfirmed)
            return Result.Success();

        var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
        await emailService.SendEmailConfirmationAsync(user, IdentityCodes.Encode(token), cancellationToken);

        return Result.Success();
    }
}
