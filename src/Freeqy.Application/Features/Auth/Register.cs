using FluentValidation;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;

namespace Freeqy.Application.Features.Auth;

public sealed record RegisterCommand(
    string Email,
    string UserName,
    string Password,
    string FirstName,
    string LastName) : ICommand<Guid>;

internal sealed class RegisterCommandValidator : AbstractValidator<RegisterCommand>
{
    public RegisterCommandValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.UserName).ValidUserName();
        RuleFor(x => x.Password).StrongPassword();
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
    }
}

public sealed class RegisterCommandHandler(UserManager<User> userManager, IEmailService emailService)
    : ICommandHandler<RegisterCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(RegisterCommand command, CancellationToken cancellationToken)
    {
        if (await userManager.FindByEmailAsync(command.Email) is not null)
            return UserErrors.DuplicateEmail;

        if (await userManager.FindByNameAsync(command.UserName) is not null)
            return UserErrors.DuplicateUserName;

        var user = User.Create(command.Email, command.UserName, command.FirstName, command.LastName);

        var created = await userManager.CreateAsync(user, command.Password);
        if (!created.Succeeded)
            return created.ToValidationError();

        await userManager.AddToRoleAsync(user, Roles.User);

        var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
        await emailService.SendEmailConfirmationAsync(user, IdentityCodes.Encode(token), cancellationToken);

        return user.Id;
    }
}
