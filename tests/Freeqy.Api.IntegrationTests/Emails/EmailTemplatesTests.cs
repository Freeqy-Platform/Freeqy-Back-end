using Freeqy.Infrastructure.Email;

namespace Freeqy.Api.IntegrationTests.Emails;

/// <summary>
/// The templates are pure functions: these check the layout, the plain-text version and the encoding of every email
/// without the API (the captured emails in the endpoint tests only hold the HTML).
/// </summary>
public sealed class EmailTemplatesTests
{
    private const string Name = "Ali <img src=x>";
    private const string Url = "https://app.freeqy.test/x?a=1&b=2";

    public static TheoryData<string, EmailContent> AllEmails() => new()
    {
        { "confirmation", EmailTemplates.EmailConfirmation(Name, Url) },
        { "reset", EmailTemplates.PasswordReset(Name, Url) },
        { "supervisor", EmailTemplates.SupervisorInvitation(Name, "Proj <x>", Url) },
        { "welcome", EmailTemplates.Welcome(Name, Url) },
        { "password-changed", EmailTemplates.PasswordChanged(Name, Url) },
        { "deletion-code", EmailTemplates.AccountDeletionCode(Name, "123456") },
        { "deletion-requested", EmailTemplates.AccountDeletionRequested(Name, new DateTime(2027, 1, 4, 10, 0, 0, DateTimeKind.Utc), Url) },
        { "deletion-cancelled", EmailTemplates.AccountDeletionCancelled(Name, Url) },
        { "deleted", EmailTemplates.AccountDeleted(Name) },
        { "blocked", EmailTemplates.AccountBlocked(Name, "Reason <script>") },
    };

    [Theory]
    [MemberData(nameof(AllEmails))]
    public void Every_email_uses_the_layout_has_a_text_version_and_encodes_user_values(string _, EmailContent email)
    {
        email.Subject.ShouldNotBeNullOrWhiteSpace();

        email.Html.ShouldStartWith("<!DOCTYPE html>");
        email.Html.ShouldContain(">Freeqy<");
        email.Html.ShouldContain("account email");
        email.Html.ShouldNotContain("<img src=x>");
        email.Html.ShouldNotContain("<script>");
        email.Html.ShouldNotContain("Proj <x>");

        email.Text.ShouldNotBeNullOrWhiteSpace();
        email.Text.ShouldNotContain("<p");
        email.Text.ShouldContain("account email");
    }

    [Fact]
    public void Links_are_attribute_encoded_in_html_and_shown_in_full_in_text()
    {
        var email = EmailTemplates.EmailConfirmation("Ali", Url);

        email.Html.ShouldContain("href=\"https://app.freeqy.test/x?a=1&amp;b=2\"");
        email.Text.ShouldContain(Url);
        email.Text.ShouldContain("Hi Ali,");
    }

    [Fact]
    public void Deletion_requested_shows_the_date_and_how_to_cancel()
    {
        var email = EmailTemplates.AccountDeletionRequested("Ali", new DateTime(2027, 1, 4, 10, 0, 0, DateTimeKind.Utc), "https://app.freeqy.test/settings");

        email.Text.ShouldContain("January 4, 2027 (UTC)");
        email.Text.ShouldContain("cancel the deletion");
        email.Text.ShouldContain("https://app.freeqy.test/settings");
    }

    [Fact]
    public void Deletion_code_and_block_reason_are_in_both_versions()
    {
        EmailTemplates.AccountDeletionCode("Ali", "482913").Text.ShouldContain("482913");
        EmailTemplates.AccountDeletionCode("Ali", "482913").Html.ShouldContain("482913");

        var blocked = EmailTemplates.AccountBlocked("Ali", "Spam & scams");
        blocked.Text.ShouldContain("> Spam & scams");
        blocked.Html.ShouldContain("Spam &amp; scams");
    }
}
