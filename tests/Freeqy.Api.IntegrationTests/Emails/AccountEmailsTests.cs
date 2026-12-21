using System.Net;
using System.Net.Http.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;

namespace Freeqy.Api.IntegrationTests.Emails;

[Collection(ApiCollection.Name)]
public sealed class AccountEmailsTests(FreeqyApiFactory factory)
{
    [Fact]
    public async Task Confirming_the_email_sends_the_welcome_email_once()
    {
        var user = await factory.CreateUserAsync(firstName: "Mona<script>");

        var welcome = factory.Emails.Last(user.Email, "Welcome to Freeqy");
        welcome.Html.ShouldContain(">Freeqy<"); // shared layout header
        welcome.Html.ShouldContain("Mona&lt;script&gt;");
        welcome.Html.ShouldNotContain("Mona<script>");

        // Confirming again fails and sends nothing new
        var before = factory.Emails.CountTo(user.Email);
        var (userId, code) = factory.Emails.Last(user.Email, "confirm").ReadLink();
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/confirm-email", new { userId, code }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
        factory.Emails.CountTo(user.Email).ShouldBe(before);
    }

    [Fact]
    public async Task Resetting_the_password_sends_the_password_changed_email()
    {
        var user = await factory.CreateUserAsync();
        var anonymous = factory.CreateClient();

        (await anonymous.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email = user.Email }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var (userId, code) = factory.Emails.Last(user.Email, "Reset your").ReadLink();

        var before = factory.Emails.CountTo(user.Email);
        (await anonymous.PostAsJsonAsync("/api/v1/auth/reset-password", new { userId, code, newPassword = "N3w!Password" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        factory.Emails.CountTo(user.Email).ShouldBe(before + 1);
        var changed = factory.Emails.Last(user.Email, "password was changed");
        changed.Html.ShouldContain("If it wasn&#39;t you");
        changed.Html.ShouldContain("/forgotPassword");
    }

    [Fact]
    public async Task Changing_the_password_sends_the_password_changed_email()
    {
        var user = await factory.CreateUserAsync();
        var before = factory.Emails.CountTo(user.Email);

        (await user.Client.PutJsonAsync("/api/v1/users/me/password",
                new { currentPassword = TestAccounts.Password, newPassword = "N3w!Password" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        factory.Emails.CountTo(user.Email).ShouldBe(before + 1);
        factory.Emails.Last(user.Email, "password was changed").Html.ShouldContain(">Freeqy<");
    }

    [Fact]
    public async Task A_failed_password_change_sends_nothing()
    {
        var user = await factory.CreateUserAsync();
        var before = factory.Emails.CountTo(user.Email);

        (await user.Client.PutJsonAsync("/api/v1/users/me/password",
                new { currentPassword = "Wrong!Pass1", newPassword = "N3w!Password" }))
            .StatusCode.ShouldNotBe(HttpStatusCode.NoContent);

        factory.Emails.CountTo(user.Email).ShouldBe(before);
    }

    [Fact]
    public async Task Admin_block_sends_the_account_blocked_email_with_the_encoded_reason()
    {
        var user = await factory.CreateUserAsync();
        var admin = await factory.CreateAdminClientAsync();
        var before = factory.Emails.CountTo(user.Email);

        (await admin.PostJsonAsync($"/api/v1/users/{user.Id}/block", new { reason = "Spam <b>links</b> & scams" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        factory.Emails.CountTo(user.Email).ShouldBe(before + 1);
        var blocked = factory.Emails.Last(user.Email, "was blocked");
        blocked.Html.ShouldContain("Spam &lt;b&gt;links&lt;/b&gt; &amp; scams");
        blocked.Html.ShouldNotContain("<b>links</b>");

        // Blocking an already blocked account doesn't send it again
        (await admin.PostJsonAsync($"/api/v1/users/{user.Id}/block", new { reason = "again" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Emails.CountTo(user.Email).ShouldBe(before + 1);
    }
}
