using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Features.Auth;

namespace Freeqy.Api.IntegrationTests.Auth;

[Collection(ApiCollection.Name)]
public sealed class AuthEndpointsTests(FreeqyApiFactory factory)
{
    private const string Password = "Str0ng!Pass";
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Full_flow_register_confirm_login_refresh_logout()
    {
        var (email, userName) = NewIdentity();

        var register = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, userName, password = Password, firstName = "Mona", lastName = "Ali", acceptTerms = true });
        register.StatusCode.ShouldBe(HttpStatusCode.Created);

        // Can't sign in before confirming
        var early = await Login(email);
        early.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ErrorCode(early)).ShouldBe("User.EmailNotConfirmed");

        await ConfirmEmail(email);

        var login = await Login(userName);
        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        var tokens = (await login.Content.ReadFromJsonAsync<AuthResponse>())!;
        tokens.Roles.ShouldBe(["User"]);
        tokens.AccessToken.ShouldNotBeNullOrWhiteSpace();

        // Refresh rotates the token
        var refresh = await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = tokens.RefreshToken });
        refresh.StatusCode.ShouldBe(HttpStatusCode.OK);
        var rotated = (await refresh.Content.ReadFromJsonAsync<AuthResponse>())!;
        rotated.RefreshToken.ShouldNotBe(tokens.RefreshToken);

        // Logout revokes it
        (await _client.PostAsJsonAsync("/api/v1/auth/logout", new { refreshToken = rotated.RefreshToken }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = rotated.RefreshToken }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Reusing_a_rotated_refresh_token_revokes_the_whole_session()
    {
        var (email, _) = await RegisterConfirmed();
        var first = await LoginTokens(email);

        var second = (await (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = first.RefreshToken }))
            .Content.ReadFromJsonAsync<AuthResponse>())!;

        // An attacker replays the old token
        (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = first.RefreshToken }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // ...so the legitimate newer token is revoked too
        (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = second.RefreshToken }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Register_rejects_duplicate_email_and_invalid_input()
    {
        var (email, _) = await RegisterConfirmed();

        var duplicate = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, userName = NewIdentity().UserName, password = Password, firstName = "A", lastName = "B", acceptTerms = true });
        duplicate.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var invalid = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email = "not-an-email", userName = "x", password = "weak", firstName = "", lastName = "", acceptTerms = true });
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var body = await invalid.Content.ReadFromJsonAsync<JsonElement>();
        var fields = body.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToList();
        fields.ShouldContain("Email");
        fields.ShouldContain("Password");
        fields.ShouldContain("UserName");
    }

    [Fact]
    public async Task Register_requires_accepting_the_terms()
    {
        var (email, userName) = NewIdentity();

        var missing = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, userName, password = Password, firstName = "Mona", lastName = "Ali" });
        missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ErrorCode(missing)).ShouldBe("User.TermsNotAccepted");

        var declined = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, userName, password = Password, firstName = "Mona", lastName = "Ali", acceptTerms = false });
        declined.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ErrorCode(declined)).ShouldBe("User.TermsNotAccepted");

        // No account was created
        factory.Emails.CountTo(email).ShouldBe(0);
    }

    [Fact]
    public async Task Account_locks_after_five_wrong_passwords()
    {
        var (email, _) = await RegisterConfirmed();

        for (var i = 0; i < 5; i++)
            (await Login(email, "Wrong!Pass1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var locked = await Login(email);
        locked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ErrorCode(locked)).ShouldBe("User.LockedOut");
    }

    [Fact]
    public async Task Password_reset_changes_password_and_signs_out_everywhere()
    {
        var (email, _) = await RegisterConfirmed();
        var session = await LoginTokens(email);

        (await _client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var (userId, code) = factory.Emails.Last(email, "reset").ReadLink();
        const string newPassword = "N3w!Password";

        (await _client.PostAsJsonAsync("/api/v1/auth/reset-password", new { userId, code, newPassword }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Login(email)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Login(email, newPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Forgot_password_does_not_reveal_unknown_emails()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email = "nobody@freeqy.test" });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Emails.CountTo("nobody@freeqy.test").ShouldBe(0);
    }

    [Fact]
    public async Task Health_endpoint_reports_healthy()
    {
        var response = await _client.GetAsync("/health");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static (string Email, string UserName) NewIdentity()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        return ($"user_{id}@freeqy.test", $"user_{id}");
    }

    private async Task<(string Email, string UserName)> RegisterConfirmed()
    {
        var (email, userName) = NewIdentity();
        (await _client.PostAsJsonAsync("/api/v1/auth/register",
                new { email, userName, password = Password, firstName = "Test", lastName = "User", acceptTerms = true }))
            .EnsureSuccessStatusCode();
        await ConfirmEmail(email);
        return (email, userName);
    }

    private async Task ConfirmEmail(string email)
    {
        var (userId, code) = factory.Emails.Last(email, "confirm").ReadLink();
        (await _client.PostAsJsonAsync("/api/v1/auth/confirm-email", new { userId, code }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    private Task<HttpResponseMessage> Login(string emailOrUserName, string password = Password) =>
        _client.PostAsJsonAsync("/api/v1/auth/login", new { emailOrUserName, password });

    private async Task<AuthResponse> LoginTokens(string email)
    {
        var response = await Login(email);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<string?> ErrorCode(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
}
