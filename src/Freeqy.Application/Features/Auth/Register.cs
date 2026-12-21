using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Legal;
using Freeqy.Domain.Common;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Auth;

/// <param name="AcceptTerms">
/// Must be true (else 400 <c>User.TermsNotAccepted</c>): the user accepts the current terms of use and privacy policy,
/// which are recorded when published.
/// </param>
public sealed record RegisterCommand(
    string Email,
    string UserName,
    string Password,
    string FirstName,
    string LastName,
    bool AcceptTerms = false) : ICommand<Guid>
{
    /// <summary>Set by the controller from the connection, never from the request body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? IpAddress { get; init; }
}

internal sealed class RegisterCommandValidator : AbstractValidator<RegisterCommand>
{
    public RegisterCommandValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.UserName).ValidUserName();
        RuleFor(x => x.Password).StrongPassword();
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
        // AcceptTerms is checked by the handler, so the answer carries the code User.TermsNotAccepted
    }
}

public sealed class RegisterCommandHandler(
    UserManager<User> userManager,
    IEmailService emailService,
    IApplicationDbContext db,
    TimeProvider timeProvider,
    ILogger<RegisterCommandHandler> logger)
    : ICommandHandler<RegisterCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(RegisterCommand command, CancellationToken cancellationToken)
    {
        if (!command.AcceptTerms)
            return UserErrors.TermsNotAccepted;

        if (await userManager.FindByEmailAsync(command.Email) is not null)
            return UserErrors.DuplicateEmail;

        if (await userManager.FindByNameAsync(command.UserName) is not null)
            return UserErrors.DuplicateUserName;

        var user = User.Create(command.Email, command.UserName, command.FirstName, command.LastName);

        var created = await userManager.CreateAsync(user, command.Password);
        if (!created.Succeeded)
            return created.ToValidationError();

        await userManager.AddToRoleAsync(user, Roles.User);

        await RecordTermsAcceptanceAsync(user.Id, command.IpAddress, cancellationToken);

        // The account exists either way: a failed email is logged and the user asks for a new link (resend endpoint)
        try
        {
            var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
            await emailService.SendEmailConfirmationAsync(user, IdentityCodes.Encode(token), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sending the confirmation email to new user {UserId} failed", user.Id);
        }

        return user.Id;
    }

    /// <summary>
    /// Records acceptance of the current Terms and Privacy (when published). A failure here leaves the account created:
    /// the user is then asked through <c>mustAcceptTerms</c>.
    /// </summary>
    private async Task RecordTermsAcceptanceAsync(Guid userId, string? ipAddress, CancellationToken cancellationToken)
    {
        try
        {
            var current = await db.CurrentDocuments().ToListAsync(cancellationToken);
            if (current.Count == 0)
                return;

            await db.AddAcceptancesAsync(userId, current, ipAddress, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not record the terms acceptance of new user {UserId}", userId);
        }
    }
}
