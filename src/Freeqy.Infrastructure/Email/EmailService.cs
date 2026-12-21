using System.ComponentModel.DataAnnotations;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Domain.Users;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Freeqy.Infrastructure.Email;

public sealed class AppUrlOptions
{
    public const string SectionName = "App";

    /// <summary>Where email links point, e.g. https://freeqy.com</summary>
    [Required, Url]
    public string FrontendUrl { get; init; } = string.Empty;
}

public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";

    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 587;
    public string UserName { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string FromAddress { get; init; } = string.Empty;
    public string FromName { get; init; } = "Freeqy";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
}

/// <summary>
/// Low-level "send this email to that address". Swappable so tests and local development don't need SMTP.
/// </summary>
public interface IEmailSender
{
    Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken);

    /// <summary>
    /// Sends the HTML body with a plain-text alternative (multipart/alternative). Senders that don't support a text
    /// body fall back to HTML only.
    /// </summary>
    Task SendAsync(string to, string subject, string htmlBody, string? textBody, CancellationToken cancellationToken) =>
        SendAsync(to, subject, htmlBody, cancellationToken);
}

internal sealed class SmtpEmailSender(IOptions<SmtpOptions> options) : IEmailSender
{
    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken) =>
        SendAsync(to, subject, htmlBody, null, cancellationToken);

    public async Task SendAsync(string to, string subject, string htmlBody, string? textBody, CancellationToken cancellationToken)
    {
        var smtp = options.Value;

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(smtp.FromName, smtp.FromAddress));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        // With both bodies, MimeKit builds multipart/alternative (text first, HTML preferred)
        message.Body = new BodyBuilder { HtmlBody = htmlBody, TextBody = textBody }.ToMessageBody();

        using var client = new SmtpClient();
        await client.ConnectAsync(smtp.Host, smtp.Port, SecureSocketOptions.StartTlsWhenAvailable, cancellationToken);
        if (!string.IsNullOrEmpty(smtp.UserName))
            await client.AuthenticateAsync(smtp.UserName, smtp.Password, cancellationToken);
        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }
}

/// <summary>
/// Development only: writes emails (including their links) to the log instead of sending them.
/// Never registered outside Development.
/// </summary>
internal sealed class LoggingEmailSender(ILogger<LoggingEmailSender> logger) : IEmailSender
{
    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken) =>
        SendAsync(to, subject, htmlBody, null, cancellationToken);

    public Task SendAsync(string to, string subject, string htmlBody, string? textBody, CancellationToken cancellationToken)
    {
        // The text version is shorter to read in a log and has every link in full
        logger.LogWarning("SMTP not configured. Email to {To} with subject {Subject}:\n{Body}", to, subject, textBody ?? htmlBody);
        return Task.CompletedTask;
    }
}

internal sealed class EmailService(IEmailSender sender, IOptions<AppUrlOptions> appUrls) : IEmailService
{
    public Task SendEmailConfirmationAsync(User user, string code, CancellationToken cancellationToken = default)
    {
        var link = $"{FrontendUrl}/emailConfirmation?userId={user.Id}&code={Uri.EscapeDataString(code)}";
        return SendAsync(user.Email!, EmailTemplates.EmailConfirmation(user.FirstName, link), cancellationToken);
    }

    public Task SendPasswordResetAsync(User user, string code, CancellationToken cancellationToken = default)
    {
        var link = $"{FrontendUrl}/resetPassword?userId={user.Id}&code={Uri.EscapeDataString(code)}";
        return SendAsync(user.Email!, EmailTemplates.PasswordReset(user.FirstName, link), cancellationToken);
    }

    public Task SendSupervisorInvitationAsync(
        string email, string inviterName, string projectName, Guid invitationId, CancellationToken cancellationToken = default)
    {
        var link = $"{FrontendUrl}/supervisor-invitations/{invitationId}";
        return SendAsync(email, EmailTemplates.SupervisorInvitation(inviterName, projectName, link), cancellationToken);
    }

    public Task SendWelcomeAsync(User user, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email!, EmailTemplates.Welcome(user.FirstName, FrontendUrl), cancellationToken);

    public Task SendPasswordChangedAsync(User user, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email!, EmailTemplates.PasswordChanged(user.FirstName, $"{FrontendUrl}/forgotPassword"), cancellationToken);

    public Task SendAccountDeletionCodeAsync(User user, string code, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email!, EmailTemplates.AccountDeletionCode(user.FirstName, code), cancellationToken);

    public Task SendAccountDeletionRequestedAsync(User user, DateTime scheduledFor, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email!, EmailTemplates.AccountDeletionRequested(user.FirstName, scheduledFor, SettingsUrl), cancellationToken);

    public Task SendAccountDeletionCancelledAsync(User user, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email!, EmailTemplates.AccountDeletionCancelled(user.FirstName, FrontendUrl), cancellationToken);

    public Task SendAccountDeletedAsync(string email, string firstName, CancellationToken cancellationToken = default) =>
        SendAsync(email, EmailTemplates.AccountDeleted(firstName), cancellationToken);

    public Task SendAccountBlockedAsync(User user, string reason, CancellationToken cancellationToken = default) =>
        SendAsync(user.Email!, EmailTemplates.AccountBlocked(user.FirstName, reason), cancellationToken);

    private string FrontendUrl => appUrls.Value.FrontendUrl.TrimEnd('/');

    private string SettingsUrl => $"{FrontendUrl}/settings";

    private Task SendAsync(string to, EmailContent email, CancellationToken cancellationToken) =>
        sender.SendAsync(to, email.Subject, email.Html, email.Text, cancellationToken);
}
