using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Features.Legal;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Legal;

namespace Freeqy.Api.IntegrationTests.Legal;

/// <summary>
/// The collection shares one database, so other tests here may have published versions already: every test publishes
/// its own new version (the next number) instead of assuming what exists.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class LegalEndpointsTests(FreeqyApiFactory factory)
{
    private const string AdminRoute = "/api/v1/admin/legal";

    [Fact]
    public async Task Current_document_is_404_until_published_then_returns_the_latest_version()
    {
        var anonymous = factory.CreateClient();
        var before = await anonymous.GetAsync("/api/v1/legal/terms");
        if (before.StatusCode == HttpStatusCode.NotFound)
            (await before.ErrorCodeAsync()).ShouldBe("Legal.NotFound");
        else
            before.StatusCode.ShouldBe(HttpStatusCode.OK);

        var admin = await factory.CreateAdminClientAsync();
        var published = await PublishAsync(admin, LegalDocumentType.Terms, content: "# Terms\nBe kind.", summary: "First draft");

        var current = await (await anonymous.GetAsync("/api/v1/legal/terms")).ReadAsync<LegalDocumentResponse>();
        current.Id.ShouldBe(published.Id);
        current.Type.ShouldBe(LegalDocumentType.Terms);
        current.Version.ShouldBe(published.Version);
        current.Content.ShouldBe("# Terms\nBe kind.");
        current.ChangeSummary.ShouldBe("First draft");

        var next = await PublishAsync(admin, LegalDocumentType.Terms, url: "https://freeqy.test/terms");
        next.Version.ShouldBe(published.Version + 1);
        (await (await anonymous.GetAsync("/api/v1/legal/terms")).ReadAsync<LegalDocumentResponse>()).Id.ShouldBe(next.Id);

        var versions = await (await anonymous.GetAsync("/api/v1/legal/terms/versions")).ReadAsync<List<LegalDocumentVersionResponse>>();
        versions[0].Id.ShouldBe(next.Id);
        versions[1].Id.ShouldBe(published.Id);

        var privacy = await PublishAsync(admin, LegalDocumentType.Privacy, content: "We keep little.");
        (await (await anonymous.GetAsync("/api/v1/legal/privacy")).ReadAsync<LegalDocumentResponse>()).Id.ShouldBe(privacy.Id);
    }

    [Fact]
    public async Task Publishing_needs_an_admin()
    {
        var body = new { type = "Terms", title = "Terms", content = "Text" };

        (await factory.CreateClient().PostJsonAsync(AdminRoute, body)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var user = await factory.CreateUserAsync();
        (await user.Client.PostJsonAsync(AdminRoute, body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Publishing_rejects_a_version_that_is_not_higher_and_missing_text()
    {
        var admin = await factory.CreateAdminClientAsync();
        var current = await PublishAsync(admin, LegalDocumentType.Privacy, content: "Privacy");

        var same = await admin.PostJsonAsync(AdminRoute, new { type = "Privacy", version = current.Version, title = "Privacy", content = "Again" });
        same.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await same.ErrorCodeAsync()).ShouldBe("Legal.VersionNotGreater");

        if (current.Version > 1)
            (await admin.PostJsonAsync(AdminRoute, new { type = "Privacy", version = current.Version - 1, title = "Privacy", content = "Old" }))
                .StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var empty = await admin.PostJsonAsync(AdminRoute, new { type = "Privacy", title = "Privacy", content = "  " });
        empty.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await empty.ErrorCodeAsync()).ShouldBe("Legal.ContentRequired");

        (await admin.PostJsonAsync(AdminRoute, new { type = "Privacy", title = "Privacy", url = "ftp://nope" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // A higher explicit version is fine
        var jumped = await admin.PostJsonAsync(AdminRoute, new { type = "Privacy", version = current.Version + 5, title = "Privacy", content = "New" });
        (await jumped.ReadAsync<LegalDocumentResponse>()).Version.ShouldBe(current.Version + 5);
    }

    [Fact]
    public async Task Accepting_needs_sign_in()
    {
        (await factory.CreateClient().PostJsonAsync("/api/v1/legal/accept", new { types = new[] { "Terms" } }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Must_accept_terms_after_a_new_version_until_accepted()
    {
        var admin = await factory.CreateAdminClientAsync();
        await PublishAsync(admin, LegalDocumentType.Terms, content: "Terms");
        await PublishAsync(admin, LegalDocumentType.Privacy, content: "Privacy");

        // Registering accepted the current versions
        var user = await factory.CreateUserAsync();
        (await MeAsync(user)).MustAcceptTerms.ShouldBeFalse();

        var oldTerms = await (await user.Client.GetAsync("/api/v1/legal/terms")).ReadAsync<LegalDocumentResponse>();
        var newTerms = await PublishAsync(admin, LegalDocumentType.Terms, content: "Terms v-next", summary: "New section");
        (await MeAsync(user)).MustAcceptTerms.ShouldBeTrue();

        // Not a private-only field of the public profile
        var publicJson = await (await user.Client.GetAsync($"/api/v1/users/{user.Id}")).Content.ReadFromJsonAsync<JsonElement>();
        publicJson.TryGetProperty("mustAcceptTerms", out _).ShouldBeFalse();
        publicJson.TryGetProperty("deletionScheduledFor", out _).ShouldBeFalse();

        var stale = await user.Client.PostJsonAsync("/api/v1/legal/accept", new { documentIds = new[] { oldTerms.Id } });
        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await stale.ErrorCodeAsync()).ShouldBe("Legal.NotCurrent");

        (await user.Client.PostJsonAsync("/api/v1/legal/accept", new { documentIds = new[] { newTerms.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var me = await MeAsync(user);
        me.MustAcceptTerms.ShouldBeFalse();
        me.DeletionScheduledFor.ShouldBeNull();

        // Idempotent
        (await user.Client.PostJsonAsync("/api/v1/legal/accept", new { documentIds = new[] { newTerms.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // By type
        await PublishAsync(admin, LegalDocumentType.Privacy, content: "Privacy v-next");
        (await MeAsync(user)).MustAcceptTerms.ShouldBeTrue();
        (await user.Client.PostJsonAsync("/api/v1/legal/accept", new { types = new[] { "Privacy", "Terms" } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MeAsync(user)).MustAcceptTerms.ShouldBeFalse();
    }

    [Fact]
    public async Task Accepting_rejects_unknown_documents_and_an_empty_request()
    {
        var user = await factory.CreateUserAsync();

        var unknown = await user.Client.PostJsonAsync("/api/v1/legal/accept", new { documentIds = new[] { Guid.NewGuid() } });
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await unknown.ErrorCodeAsync()).ShouldBe("Legal.NotFound");

        (await user.Client.PostJsonAsync("/api/v1/legal/accept", new { }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task<LegalDocumentResponse> PublishAsync(
        HttpClient admin, LegalDocumentType type, string? content = null, string? url = null, string? summary = null)
    {
        var response = await admin.PostJsonAsync(AdminRoute,
            new { type, title = $"{type} policy", content, url, changeSummary = summary });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<LegalDocumentResponse>();
    }

    private static async Task<MyProfileResponse> MeAsync(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/users/me")).ReadAsync<MyProfileResponse>();
}
