using System.Globalization;

namespace Freeqy.Infrastructure.Email;

/// <summary>
/// Every transactional email, rendered on the shared <see cref="EmailBuilder"/> layout. Pure functions (no I/O), so
/// they are easy to test. Links are built by the caller from <c>App:FrontendUrl</c>.
/// </summary>
public static class EmailTemplates
{
    public static EmailContent EmailConfirmation(string firstName, string link) =>
        new EmailBuilder("Confirm your email")
            .Preheader("One click to finish setting up your Freeqy account.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("Thanks for signing up for Freeqy. Please confirm your email address to finish setting up your account.")
            .Button("Confirm email", link)
            .Paragraph("If you didn't create a Freeqy account, you can ignore this email.")
            .Build("Confirm your Freeqy email");

    public static EmailContent PasswordReset(string firstName, string link) =>
        new EmailBuilder("Reset your password")
            .Preheader("Use this link to choose a new Freeqy password.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("We received a request to reset the password of your Freeqy account. Click the button below to choose a new one.")
            .Button("Reset password", link)
            .Paragraph("If you didn't ask for this, you can ignore this email: your password stays the same.")
            .Build("Reset your Freeqy password");

    public static EmailContent SupervisorInvitation(string inviterName, string projectName, string link) =>
        new EmailBuilder("You're invited to supervise a project")
            .Preheader($"{inviterName} invited you to supervise {projectName} on Freeqy.")
            .Paragraph("Hi,")
            .Paragraph($"{inviterName} invited you to supervise the project \"{projectName}\" on Freeqy.")
            .Paragraph("Open the invitation to accept or decline it. If you don't have a Freeqy account yet, you can create one with this email address.")
            .Button("View invitation", link)
            .Build($"You're invited to supervise {projectName} on Freeqy");

    public static EmailContent Welcome(string firstName, string appLink) =>
        new EmailBuilder("Welcome to Freeqy")
            .Preheader("Your email is confirmed. Here's how to get started.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("Your email is confirmed and your Freeqy account is ready.")
            .Paragraph("Complete your profile with your skills, find projects that match them, join or build a team, and start working together.")
            .Button("Go to Freeqy", appLink)
            .Build("Welcome to Freeqy");

    public static EmailContent PasswordChanged(string firstName, string forgotPasswordLink) =>
        new EmailBuilder("Your password was changed")
            .Preheader("The password of your Freeqy account was just changed.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("The password of your Freeqy account was just changed, and you were signed out of every device.")
            .Paragraph("If this was you, there's nothing else to do.")
            .Paragraph("If it wasn't you, reset your password right away with the link below and contact Freeqy support.")
            .Button("Reset password", forgotPasswordLink)
            .Build("Your Freeqy password was changed");

    public static EmailContent AccountDeletionCode(string firstName, string code) =>
        new EmailBuilder("Confirm your account deletion")
            .Preheader("Your code to confirm deleting your Freeqy account.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("Use this code to confirm that you want to delete your Freeqy account:")
            .Code(code)
            .Paragraph("If you didn't ask to delete your account, ignore this email and nothing will happen. You may also want to check your account's security.")
            .Build("Your Freeqy account deletion code");

    public static EmailContent AccountDeletionRequested(string firstName, DateTime scheduledForUtc, string settingsLink) =>
        new EmailBuilder("Your account is scheduled for deletion")
            .Preheader($"Your Freeqy account will be deleted on {FormatDate(scheduledForUtc)}.")
            .Paragraph($"Hi {firstName},")
            .Paragraph($"We received your request to delete your Freeqy account. It will be deleted permanently on {FormatDate(scheduledForUtc)}.")
            .Paragraph("Changed your mind? Sign in before then and cancel the deletion from your account settings. Your account stays exactly as it is.")
            .Button("Open account settings", settingsLink)
            .Paragraph("If you didn't ask for this, sign in, cancel the deletion and change your password.")
            .Build("Your Freeqy account is scheduled for deletion");

    public static EmailContent AccountDeletionCancelled(string firstName, string appLink) =>
        new EmailBuilder("Your account deletion was cancelled")
            .Preheader("Your Freeqy account won't be deleted.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("The deletion of your Freeqy account was cancelled. Your account and everything in it stay as they are.")
            .Paragraph("If you didn't cancel it, change your password and contact Freeqy support.")
            .Button("Go to Freeqy", appLink)
            .Build("Your Freeqy account deletion was cancelled");

    public static EmailContent AccountDeleted(string firstName) =>
        new EmailBuilder("Your account was deleted")
            .Preheader("Your Freeqy account has been deleted.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("Your Freeqy account was deleted as you asked. Your profile and personal data were removed, and content you shared in projects now shows as \"Deleted user\".")
            .Paragraph("Thanks for being part of Freeqy. You're welcome to create a new account at any time.")
            .Build("Your Freeqy account was deleted");

    public static EmailContent AccountBlocked(string firstName, string reason) =>
        new EmailBuilder("Your account was blocked")
            .Preheader("A Freeqy administrator blocked your account.")
            .Paragraph($"Hi {firstName},")
            .Paragraph("A Freeqy administrator blocked your account, so you can no longer sign in. The reason given:")
            .Quote(reason)
            .Paragraph("If you think this is a mistake, contact Freeqy support by replying to this email.")
            .Build("Your Freeqy account was blocked");

    /// <summary>e.g. "January 4, 2027 (UTC)".</summary>
    public static string FormatDate(DateTime utc) =>
        utc.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture) + " (UTC)";
}
