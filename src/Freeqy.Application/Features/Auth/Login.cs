using FluentValidation;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;

namespace Freeqy.Application.Features.Auth;

public sealed record LoginCommand(string EmailOrUserName, string Password) : ICommand<AuthResponse>;

internal sealed class LoginCommandValidator : AbstractValidator<LoginCommand>
{
    public LoginCommandValidator()
    {
        RuleFor(x => x.EmailOrUserName).NotEmpty().MaximumLength(256);
        RuleFor(x => x.Password).NotEmpty();
    }
}

public sealed class LoginCommandHandler(UserManager<User> userManager, AuthTokenIssuer tokenIssuer)
    : ICommandHandler<LoginCommand, AuthResponse>
{
    public async ValueTask<Result<AuthResponse>> Handle(LoginCommand command, CancellationToken cancellationToken)
    {
        var user = command.EmailOrUserName.Contains('@')
            ? await userManager.FindByEmailAsync(command.EmailOrUserName)
            : await userManager.FindByNameAsync(command.EmailOrUserName);

        if (user is null)
            return UserErrors.InvalidCredentials;

        if (await userManager.IsLockedOutAsync(user))
            return UserErrors.LockedOut;

        if (!await userManager.CheckPasswordAsync(user, command.Password))
        {
            // Counts toward lockout (configured in Infrastructure)
            await userManager.AccessFailedAsync(user);
            return UserErrors.InvalidCredentials;
        }

        // Checked only after the password, so these don't reveal which accounts exist
        if (user.IsBlocked)
            return UserErrors.Blocked;

        if (!user.EmailConfirmed)
            return UserErrors.EmailNotConfirmed;

        await userManager.ResetAccessFailedCountAsync(user);

        return await tokenIssuer.IssueAsync(user, rotatedFrom: null, cancellationToken);
    }
}
