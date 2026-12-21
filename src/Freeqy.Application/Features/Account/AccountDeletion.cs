using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Account;

public static class AccountErrors
{
    public static readonly Error InvalidDeletionCode = Error.Validation("Account.InvalidDeletionCode", "The confirmation code is invalid or has expired.");
    public static readonly Error HasPassword = Error.Conflict("Account.HasPassword", "This account has a password: confirm the deletion with it.");
}

/// <summary>Checks other modules use while an account waits for deletion.</summary>
public static class AccountDeletionQueries
{
    /// <summary>True when the user asked for deletion and it hasn't run or been cancelled: they can't take ownership.</summary>
    public static Task<bool> IsDeletionPendingAsync(this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(u => u.Id == userId && u.DeletionScheduledFor != null && u.AccountDeletedAt == null, cancellationToken);
}

internal static class AccountDeletionRules
{
    /// <summary>The purpose of the emailed deletion code (Identity's 6-digit TOTP email token, nothing stored).</summary>
    public const string CodePurpose = "AccountDeletion";

    /// <summary>
    /// True when the user owns a project or a team (not deleted). Those must be moved, handed over or deleted first.
    /// A team-owned project counts only through the team.
    /// </summary>
    public static async Task<bool> OwnsProjectsOrTeamsAsync(IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await db.Projects.AnyAsync(p => p.OwnerType == ProjectOwnerType.User && p.OwnerUserId == userId, cancellationToken) ||
        await db.TeamMembers.AnyAsync(m => m.UserId == userId && m.Role == TeamRole.Owner && db.Teams.Any(t => t.Id == m.TeamId), cancellationToken);
}

// ---------- Status ----------

/// <summary>Whether a deletion is pending, and whether the account confirms with a password or an emailed code.</summary>
public sealed record AccountDeletionStatusResponse(bool IsPending, DateTime? RequestedAt, DateTime? ScheduledFor, bool HasPassword);

public sealed record GetAccountDeletionStatusQuery : IQuery<AccountDeletionStatusResponse>;

public sealed class GetAccountDeletionStatusQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetAccountDeletionStatusQuery, AccountDeletionStatusResponse>
{
    public async ValueTask<Result<AccountDeletionStatusResponse>> Handle(GetAccountDeletionStatusQuery query, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == currentUser.Id && u.AccountDeletedAt == null)
            .Select(u => new { u.DeletionRequestedAt, u.DeletionScheduledFor, HasPassword = u.PasswordHash != null })
            .FirstOrDefaultAsync(cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        return new AccountDeletionStatusResponse(
            user.DeletionScheduledFor is not null, user.DeletionRequestedAt, user.DeletionScheduledFor, user.HasPassword);
    }
}

// ---------- Code (OAuth-only accounts) ----------

/// <summary>Emails a 6-digit code to an account without a password (OAuth only). Accounts with a password get 409.</summary>
public sealed record SendAccountDeletionCodeCommand : ICommand;

public sealed class SendAccountDeletionCodeCommandHandler(
    UserManager<User> userManager,
    ICurrentUser currentUser,
    IEmailService emailService,
    ILogger<SendAccountDeletionCodeCommandHandler> logger) : ICommandHandler<SendAccountDeletionCodeCommand>
{
    public async ValueTask<Result> Handle(SendAccountDeletionCodeCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(currentUser.Id!.Value.ToString());
        if (user is null || user.IsDeleted)
            return UserErrors.NotFound;

        if (await userManager.HasPasswordAsync(user))
            return AccountErrors.HasPassword;

        var code = await userManager.GenerateUserTokenAsync(user, TokenOptions.DefaultEmailProvider, AccountDeletionRules.CodePurpose);
        try
        {
            await emailService.SendAccountDeletionCodeAsync(user, code, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sending the account deletion code to user {UserId} failed", user.Id);
        }

        return Result.Success();
    }
}

// ---------- Request ----------

/// <summary>
/// Schedules the deletion after <see cref="User.DeletionGracePeriod"/>. Confirmed with the password, or with the emailed
/// code when the account has none. Refused (409) while the user owns a project or a team. Signs out every device.
/// Asking again while pending keeps the first date.
/// </summary>
public sealed record RequestAccountDeletionCommand(string? Password, string? Code) : ICommand<AccountDeletionStatusResponse>;

internal sealed class RequestAccountDeletionCommandValidator : AbstractValidator<RequestAccountDeletionCommand>
{
    public RequestAccountDeletionCommandValidator()
    {
        RuleFor(x => x.Password).MaximumLength(256);
        RuleFor(x => x.Code).MaximumLength(16);
    }
}

public sealed class RequestAccountDeletionCommandHandler(
    UserManager<User> userManager,
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IEmailService emailService,
    TimeProvider timeProvider,
    ILogger<RequestAccountDeletionCommandHandler> logger) : ICommandHandler<RequestAccountDeletionCommand, AccountDeletionStatusResponse>
{
    public async ValueTask<Result<AccountDeletionStatusResponse>> Handle(RequestAccountDeletionCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(currentUser.Id!.Value.ToString());
        if (user is null || user.IsDeleted)
            return UserErrors.NotFound;

        // Wrong passwords and codes count toward the same lockout as sign-in, so a stolen access token can't guess them
        if (await userManager.IsLockedOutAsync(user))
            return UserErrors.LockedOut;

        if (await userManager.HasPasswordAsync(user))
        {
            if (string.IsNullOrEmpty(command.Password) || !await userManager.CheckPasswordAsync(user, command.Password))
            {
                await userManager.AccessFailedAsync(user);
                return UserErrors.InvalidPassword;
            }
        }
        else if (string.IsNullOrWhiteSpace(command.Code) ||
                 !await userManager.VerifyUserTokenAsync(user, TokenOptions.DefaultEmailProvider, AccountDeletionRules.CodePurpose, command.Code.Trim()))
        {
            await userManager.AccessFailedAsync(user);
            return AccountErrors.InvalidDeletionCode;
        }

        if (await AccountDeletionRules.OwnsProjectsOrTeamsAsync(db, user.Id, cancellationToken))
            return UserErrors.OwnsProjectsOrTeams;

        var wasPending = user.IsDeletionPending;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var requested = user.RequestDeletion(now);
        if (requested.IsFailure)
            return requested.Error;

        await db.SaveChangesAsync(cancellationToken);

        await db.RefreshTokens
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

        if (!wasPending)
        {
            try
            {
                await emailService.SendAccountDeletionRequestedAsync(user, user.DeletionScheduledFor!.Value, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sending the deletion-requested email to user {UserId} failed", user.Id);
            }
        }

        return new AccountDeletionStatusResponse(true, user.DeletionRequestedAt, user.DeletionScheduledFor, user.PasswordHash is not null);
    }
}

// ---------- Cancel ----------

/// <summary>Stops a pending deletion. 409 when nothing is pending.</summary>
public sealed record CancelAccountDeletionCommand : ICommand;

public sealed class CancelAccountDeletionCommandHandler(
    UserManager<User> userManager,
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IEmailService emailService,
    ILogger<CancelAccountDeletionCommandHandler> logger) : ICommandHandler<CancelAccountDeletionCommand>
{
    public async ValueTask<Result> Handle(CancelAccountDeletionCommand command, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(currentUser.Id!.Value.ToString());
        if (user is null || user.IsDeleted)
            return UserErrors.NotFound;

        var cancelled = user.CancelDeletion();
        if (cancelled.IsFailure)
            return cancelled;

        await db.SaveChangesAsync(cancellationToken);

        try
        {
            await emailService.SendAccountDeletionCancelledAsync(user, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sending the deletion-cancelled email to user {UserId} failed", user.Id);
        }

        return Result.Success();
    }
}
