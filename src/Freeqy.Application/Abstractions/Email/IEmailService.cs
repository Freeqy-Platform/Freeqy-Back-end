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
}
