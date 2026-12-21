using Freeqy.Domain.Users;

namespace Freeqy.Application.Abstractions.Email;

/// <summary>
/// Sends the platform's transactional emails. Infrastructure builds the links (frontend URL) and templates.
/// Codes passed in are already URL-safe.
/// </summary>
public interface IEmailService
{
    Task SendEmailConfirmationAsync(User user, string code, CancellationToken cancellationToken = default);
    Task SendPasswordResetAsync(User user, string code, CancellationToken cancellationToken = default);

    /// <summary>To an email that may not have an account yet; the link opens the invitation in the app.</summary>
    Task SendSupervisorInvitationAsync(string email, string inviterName, string projectName, Guid invitationId, CancellationToken cancellationToken = default);

    /// <summary>After the email is confirmed.</summary>
    Task SendWelcomeAsync(User user, CancellationToken cancellationToken = default);

    /// <summary>After the password was changed or reset, so the owner notices if it wasn't them.</summary>
    Task SendPasswordChangedAsync(User user, CancellationToken cancellationToken = default);

    /// <summary>The code an account without a password (OAuth only) sends back to confirm its deletion request.</summary>
    Task SendAccountDeletionCodeAsync(User user, string code, CancellationToken cancellationToken = default);

    /// <summary>The deletion is scheduled for <paramref name="scheduledFor"/> (UTC); signing in and cancelling stops it.</summary>
    Task SendAccountDeletionRequestedAsync(User user, DateTime scheduledFor, CancellationToken cancellationToken = default);

    Task SendAccountDeletionCancelledAsync(User user, CancellationToken cancellationToken = default);

    /// <summary>Sent after the account is gone, so it takes the address and name captured before anonymizing.</summary>
    Task SendAccountDeletedAsync(string email, string firstName, CancellationToken cancellationToken = default);

    /// <summary>An admin blocked the account (directly or after a report).</summary>
    Task SendAccountBlockedAsync(User user, string reason, CancellationToken cancellationToken = default);
}
