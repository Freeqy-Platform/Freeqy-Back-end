using System.Text.RegularExpressions;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;

namespace Freeqy.Application.Features.Auth;

/// <summary>
/// Sign in (or sign up) with an identity the OAuth provider has already verified.
/// The API layer reads these values from the provider callback.
/// </summary>
public sealed record ExternalLoginCommand(
    string Provider,
    string ProviderKey,
    string Email,
    string? FirstName,
    string? LastName,
    string? PreferredUserName) : ICommand<AuthResponse>;

public sealed partial class ExternalLoginCommandHandler(UserManager<User> userManager, AuthTokenIssuer tokenIssuer)
    : ICommandHandler<ExternalLoginCommand, AuthResponse>
{
    public async ValueTask<Result<AuthResponse>> Handle(ExternalLoginCommand command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.Email) || string.IsNullOrWhiteSpace(command.ProviderKey))
            return UserErrors.InvalidExternalLogin;

        var user = await userManager.FindByLoginAsync(command.Provider, command.ProviderKey);

        if (user is null)
        {
            // Google and GitHub only return verified emails, so linking by email is safe
            user = await userManager.FindByEmailAsync(command.Email);

            if (user is null)
            {
                var userName = await GenerateUniqueUserNameAsync(command.PreferredUserName ?? command.Email.Split('@')[0]);
                user = User.Create(command.Email, userName, command.FirstName ?? string.Empty, command.LastName ?? string.Empty, emailConfirmed: true);

                var created = await userManager.CreateAsync(user);
                if (!created.Succeeded)
                    return created.ToValidationError();

                await userManager.AddToRoleAsync(user, Roles.User);
            }
            else if (!user.EmailConfirmed)
            {
                // The provider just proved ownership of this email
                user.EmailConfirmed = true;
                await userManager.UpdateAsync(user);
            }

            var linked = await userManager.AddLoginAsync(user, new UserLoginInfo(command.Provider, command.ProviderKey, command.Provider));
            if (!linked.Succeeded)
                return UserErrors.InvalidExternalLogin;
        }

        if (user.IsBlocked)
            return UserErrors.Blocked;

        return await tokenIssuer.IssueAsync(user, rotatedFrom: null, cancellationToken);
    }

    private async Task<string> GenerateUniqueUserNameAsync(string preferred)
    {
        var baseName = InvalidUserNameChars().Replace(preferred, string.Empty);
        if (baseName.Length < 3)
            baseName = "user";
        if (baseName.Length > 25)
            baseName = baseName[..25];

        var candidate = baseName;
        for (var i = 1; await userManager.FindByNameAsync(candidate) is not null; i++)
            candidate = $"{baseName}{i}";

        return candidate;
    }

    [GeneratedRegex("[^a-zA-Z0-9_.-]")]
    private static partial Regex InvalidUserNameChars();
}
