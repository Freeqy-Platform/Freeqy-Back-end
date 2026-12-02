using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Catalog;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Catalog;

namespace Freeqy.Api.IntegrationTests.Catalog;

[Collection(ApiCollection.Name)]
public sealed class CatalogEndpointsTests(FreeqyApiFactory factory)
{
    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid().ToString("N")[..8]}";

    [Fact]
    public async Task Default_tracks_are_seeded_and_public()
    {
        var anonymous = factory.CreateClient();

        var tracks = await (await anonymous.GetAsync("/api/v1/catalog/tracks?pageSize=100"))
            .ReadAsync<PagedResponse<CatalogItemResponse>>();

        tracks.Items.Select(t => t.Name).ShouldContain("Backend");
        tracks.Items.ShouldAllBe(t => t.IsActive);
    }

    [Fact]
    public async Task Unknown_catalog_is_not_found()
    {
        (await factory.CreateClient().GetAsync("/api/v1/catalog/planets")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("tracks")]
    [InlineData("skills")]
    [InlineData("technologies")]
    [InlineData("categories")]
    public async Task Admin_creates_renames_and_deactivates_items(string kind)
    {
        var admin = await factory.CreateAdminClientAsync();
        var name = Unique("Item");

        var created = await admin.PostJsonAsync($"/api/v1/catalog/{kind}", new { name = $"  {name}  " });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var item = await created.ReadAsync<CatalogItemResponse>();
        item.Name.ShouldBe(name);

        // Same name, different case → conflict
        (await admin.PostJsonAsync($"/api/v1/catalog/{kind}", new { name = name.ToUpperInvariant() }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var renamed = Unique("Renamed");
        var updated = await (await admin.PutJsonAsync($"/api/v1/catalog/{kind}/{item.Id}", new { name = renamed, isActive = false }))
            .ReadAsync<CatalogItemResponse>();
        updated.Name.ShouldBe(renamed);
        updated.IsActive.ShouldBeFalse();

        // Hidden from the public list, visible to admins with includeInactive
        var publicList = await (await factory.CreateClient().GetAsync($"/api/v1/catalog/{kind}?search={Uri.EscapeDataString(renamed)}"))
            .ReadAsync<PagedResponse<CatalogItemResponse>>();
        publicList.Items.ShouldBeEmpty();

        var adminList = await (await admin.GetAsync($"/api/v1/catalog/{kind}?includeInactive=true&search={Uri.EscapeDataString(renamed)}"))
            .ReadAsync<PagedResponse<CatalogItemResponse>>();
        adminList.Items.ShouldHaveSingleItem().Id.ShouldBe(item.Id);
    }

    [Fact]
    public async Task Changing_the_catalog_requires_an_admin()
    {
        var user = await factory.CreateUserAsync();
        var body = new { name = Unique("Nope") };

        (await factory.CreateClient().PostJsonAsync("/api/v1/catalog/skills", body)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await user.Client.PostJsonAsync("/api/v1/catalog/skills", body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await user.Client.PutJsonAsync($"/api/v1/catalog/tracks/{Guid.NewGuid()}", new { name = "x", isActive = true }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Updating_a_missing_item_is_not_found()
    {
        var admin = await factory.CreateAdminClientAsync();

        var response = await admin.PutJsonAsync($"/api/v1/catalog/categories/{Guid.NewGuid()}", new { name = "Ghost", isActive = true });

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.ErrorCodeAsync()).ShouldBe("Catalog.NotFound");
    }

    [Fact]
    public async Task Suggested_skill_is_usable_but_only_public_after_approval()
    {
        var user = await factory.CreateUserAsync();
        var admin = await factory.CreateAdminClientAsync();
        var name = Unique("Suggested");

        (await factory.CreateClient().PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var suggested = await (await user.Client.PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name }))
            .ReadAsync<CatalogItemResponse>();
        suggested.Status.ShouldBe(SkillStatus.Pending);

        // Suggesting it again (other casing) returns the same skill
        var again = await (await user.Client.PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name = name.ToLowerInvariant() }))
            .ReadAsync<CatalogItemResponse>();
        again.Id.ShouldBe(suggested.Id);

        (await user.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { suggested.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Owner sees it as pending; the public profile and catalog don't show it yet
        var me = await (await user.Client.GetAsync("/api/v1/users/me")).ReadAsync<MyProfileResponse>();
        me.Profile.Skills.ShouldHaveSingleItem().Status.ShouldBe(SkillStatus.Pending);
        (await PublicSkills(user.Id)).ShouldBeEmpty();

        var pending = await (await admin.GetAsync($"/api/v1/catalog/skills?skillStatus=Pending&search={Uri.EscapeDataString(name)}"))
            .ReadAsync<PagedResponse<CatalogItemResponse>>();
        pending.Items.ShouldHaveSingleItem().Id.ShouldBe(suggested.Id);

        (await admin.PostAsync($"/api/v1/catalog/skills/{suggested.Id}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PublicSkills(user.Id)).ShouldBe([name]);

        // Approving twice is a conflict
        (await admin.PostAsync($"/api/v1/catalog/skills/{suggested.Id}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Merging_a_suggestion_moves_profiles_to_the_target_skill()
    {
        var admin = await factory.CreateAdminClientAsync();
        var alice = await factory.CreateUserAsync();
        var bob = await factory.CreateUserAsync();

        var target = await (await admin.PostJsonAsync("/api/v1/catalog/skills", new { name = Unique("React") })).ReadAsync<CatalogItemResponse>();
        var duplicate = await (await alice.Client.PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name = Unique("ReactJS") }))
            .ReadAsync<CatalogItemResponse>();

        await alice.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { duplicate.Id } });
        await bob.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { duplicate.Id, target.Id } });

        (await admin.PostJsonAsync($"/api/v1/catalog/skills/{duplicate.Id}/merge", new { targetSkillId = target.Id }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        (await PublicSkills(alice.Id)).ShouldBe([target.Name]);
        (await PublicSkills(bob.Id)).ShouldBe([target.Name]);

        // The duplicate is gone
        (await admin.PostAsync($"/api/v1/catalog/skills/{duplicate.Id}/approve", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rejecting_a_suggestion_removes_it_from_profiles()
    {
        var admin = await factory.CreateAdminClientAsync();
        var user = await factory.CreateUserAsync();
        var suggestion = await (await user.Client.PostJsonAsync("/api/v1/catalog/skills/suggestions", new { name = Unique("Spam") }))
            .ReadAsync<CatalogItemResponse>();
        await user.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { suggestion.Id } });

        (await user.Client.PostAsync($"/api/v1/catalog/skills/{suggestion.Id}/reject", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsync($"/api/v1/catalog/skills/{suggestion.Id}/reject", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var me = await (await user.Client.GetAsync("/api/v1/users/me")).ReadAsync<MyProfileResponse>();
        me.Profile.Skills.ShouldBeEmpty();
    }

    private async Task<List<string>> PublicSkills(Guid userId)
    {
        var profile = await (await factory.CreateClient().GetAsync($"/api/v1/users/{userId}")).ReadAsync<PublicProfileResponse>();
        return profile.Skills.Select(s => s.Name).ToList();
    }
}
