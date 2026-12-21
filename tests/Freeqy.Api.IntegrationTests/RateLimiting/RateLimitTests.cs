using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Freeqy.Api.IntegrationTests.RateLimiting;

/// <summary>
/// Each test runs on its own host (same database, same signing key) with one policy lowered to 2 requests, so the
/// in-memory limiters start fresh and the shared host's limits stay untouched. Accounts and data are created on the
/// shared host and their tokens reused on the low-limit host.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RateLimitTests(FreeqyApiFactory factory)
{
    private const int Limit = 2;

    private WebApplicationFactory<Program> HostWithLimit(string policy) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting($"RateLimiting:{policy}:PermitLimit", Limit.ToString()));

    private static HttpClient ClientFor(WebApplicationFactory<Program> host, TestAccount account)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = account.Client.DefaultRequestHeaders.Authorization;
        return client;
    }

    private static async Task ShouldBeTooManyRequests(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, await response.Content.ReadAsStringAsync());

        response.Headers.TryGetValues("Retry-After", out var values).ShouldBeTrue();
        int.TryParse(values!.Single(), out var seconds).ShouldBeTrue();
        seconds.ShouldBeGreaterThan(0);

        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("status").GetInt32().ShouldBe(429);
    }

    [Fact]
    public async Task Messages_are_limited_per_user_with_retry_after()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var conversationId = await MessagingScenario.StartDm(ali, mona);

        await using var host = HostWithLimit("Messages");
        var aliClient = ClientFor(host, ali);
        var monaClient = ClientFor(host, mona);
        var url = $"/api/v1/conversations/{conversationId}/messages";

        for (var i = 0; i < Limit; i++)
            (await aliClient.PostJsonAsync(url, new { content = $"m{i}" })).StatusCode.ShouldBe(HttpStatusCode.Created);

        await ShouldBeTooManyRequests(await aliClient.PostJsonAsync(url, new { content = "one too many" }));

        // Another user has their own budget
        (await monaClient.PostJsonAsync(url, new { content = "hi" })).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Anonymous_public_search_is_limited_but_signed_in_users_are_not()
    {
        var user = await factory.CreateUserAsync();

        await using var host = HostWithLimit("PublicSearch");
        var anonymous = host.CreateClient();
        var signedIn = ClientFor(host, user);

        for (var i = 0; i < Limit; i++)
            (await anonymous.GetAsync("/api/v1/projects")).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldBeTooManyRequests(await anonymous.GetAsync("/api/v1/projects"));

        // The same per-IP budget covers the other public routes
        await ShouldBeTooManyRequests(await anonymous.GetAsync("/api/v1/teams"));

        for (var i = 0; i < Limit * 3; i++)
            (await signedIn.GetAsync("/api/v1/projects")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Invitations_are_limited_per_user()
    {
        var owner = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var teamId = Guid.NewGuid();

        await using var host = HostWithLimit("Invitations");
        var client = ClientFor(host, owner);
        var url = $"/api/v1/teams/{teamId}/invitations";

        // Rejected attempts still count: the limiter runs before the action
        for (var i = 0; i < Limit; i++)
            (await client.PostJsonAsync(url, new { userId = other.Id, role = "Member" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await ShouldBeTooManyRequests(await client.PostJsonAsync(url, new { userId = other.Id, role = "Member" }));
    }

    [Fact]
    public async Task Uploads_are_limited_per_user()
    {
        var user = await factory.CreateUserAsync();

        await using var host = HostWithLimit("Uploads");
        var client = ClientFor(host, user);

        static MultipartFormDataContent NotAnImage()
        {
            var file = new ByteArrayContent("not an image"u8.ToArray());
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return new MultipartFormDataContent { { file, "file", "upload.png" } };
        }

        for (var i = 0; i < Limit; i++)
            (await client.PutAsync("/api/v1/users/me/photo", NotAnImage())).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await ShouldBeTooManyRequests(await client.PutAsync("/api/v1/users/me/banner", NotAnImage()));
    }
}
