using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Freeqy.Application.Features.Auth;

namespace Freeqy.Api.IntegrationTests.Infrastructure;

public sealed record TestAccount(Guid Id, string Email, string UserName, HttpClient Client);

/// <summary>Creates confirmed accounts and signed-in clients for endpoint tests.</summary>
public static class TestAccounts
{
    public const string Password = "Str0ng!Pass";

    /// <summary>Matches the API: enums as names.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<TestAccount> CreateUserAsync(this FreeqyApiFactory factory, string firstName = "Test", string lastName = "User")
    {
        var anonymous = factory.CreateClient();
        var id = Guid.NewGuid().ToString("N")[..10];
        var email = $"user_{id}@freeqy.test";
        var userName = $"user_{id}";

        (await anonymous.PostAsJsonAsync("/api/v1/auth/register",
                new { email, userName, password = Password, firstName, lastName, acceptTerms = true }))
            .EnsureSuccessStatusCode();

        var (userId, code) = factory.Emails.Last(email, "confirm").ReadLink();
        (await anonymous.PostAsJsonAsync("/api/v1/auth/confirm-email", new { userId, code }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        return new TestAccount(userId, email, userName, await factory.SignInAsync(email, Password));
    }

    public static async Task<HttpClient> CreateAdminClientAsync(this FreeqyApiFactory factory) =>
        await factory.SignInAsync(FreeqyApiFactory.AdminEmail, FreeqyApiFactory.AdminPassword);

    public static async Task<HttpClient> SignInAsync(this FreeqyApiFactory factory, string emailOrUserName, string password)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { emailOrUserName, password });
        response.EnsureSuccessStatusCode();

        var tokens = (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        return client;
    }

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage response)
    {
        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    public static async Task<string?> ErrorCodeAsync(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    public static Task<HttpResponseMessage> PutJsonAsync<T>(this HttpClient client, string url, T body) =>
        client.PutAsJsonAsync(url, body, Json);

    public static Task<HttpResponseMessage> PostJsonAsync<T>(this HttpClient client, string url, T body) =>
        client.PostAsJsonAsync(url, body, Json);
}
