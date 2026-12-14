using System.ComponentModel.DataAnnotations;
using System.Net;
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
/// Low-level "send this HTML to that address". Swappable so tests and local development don't need SMTP.
/// </summary>
public interface IEmailSender
{
    Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken);
}

internal sealed class SmtpEmailSender(IOptions<SmtpOptions> options) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken)
    {
        var smtp = options.Value;

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(smtp.FromName, smtp.FromAddress));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();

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
    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken)
    {
        logger.LogWarning("SMTP not configured. Email to {To} with subject {Subject}:\n{Body}", to, subject, htmlBody);
        return Task.CompletedTask;
    }
}

internal sealed class EmailService(IEmailSender sender, IOptions<AppUrlOptions> appUrls) : IEmailService
{
    private static readonly string TemplatesPath = Path.Combine(AppContext.BaseDirectory, "Email", "Templates");

    public Task SendEmailConfirmationAsync(User user, string code, CancellationToken cancellationToken = default)
    {
        var link = $"{FrontendUrl}/emailConfirmation?userId={user.Id}&code={Uri.EscapeDataString(code)}";
        return SendTemplateAsync(user, "confirmation-email", "Confirm your Freeqy email", link, cancellationToken);
    }

    public Task SendPasswordResetAsync(User user, string code, CancellationToken cancellationToken = default)
    {
        var link = $"{FrontendUrl}/resetPassword?userId={user.Id}&code={Uri.EscapeDataString(code)}";
        return SendTemplateAsync(user, "reset-password", "Reset your Freeqy password", link, cancellationToken);
    }

    public async Task SendSupervisorInvitationAsync(
        string email, string inviterName, string projectName, Guid invitationId, CancellationToken cancellationToken = default)
    {
        var link = $"{FrontendUrl}/supervisor-invitations/{invitationId}";
        var html = (await File.ReadAllTextAsync(Path.Combine(TemplatesPath, "supervisor-invitation.html"), cancellationToken))
            .Replace("{{inviter}}", WebUtility.HtmlEncode(inviterName))
            .Replace("{{project}}", WebUtility.HtmlEncode(projectName))
            .Replace("{{action_url}}", WebUtility.HtmlEncode(link));

        await sender.SendAsync(email, $"You're invited to supervise {projectName} on Freeqy", html, cancellationToken);
    }

    private string FrontendUrl => appUrls.Value.FrontendUrl.TrimEnd('/');

    private async Task SendTemplateAsync(User user, string template, string subject, string link, CancellationToken cancellationToken)
    {
        var html = await File.ReadAllTextAsync(Path.Combine(TemplatesPath, $"{template}.html"), cancellationToken);
        html = html
            .Replace("{{name}}", WebUtility.HtmlEncode(user.FirstName))
            .Replace("{{action_url}}", WebUtility.HtmlEncode(link));

        await sender.SendAsync(user.Email!, subject, html, cancellationToken);
    }
}
