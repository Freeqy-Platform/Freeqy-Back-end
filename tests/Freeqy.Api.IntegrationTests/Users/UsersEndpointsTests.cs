using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Catalog;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Users;

namespace Freeqy.Api.IntegrationTests.Users;

[Collection(ApiCollection.Name)]
public sealed class UsersEndpointsTests(FreeqyApiFactory factory)
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];

    [Fact]
    public async Task Owner_updates_profile_and_public_view_hides_private_data()
    {
        var user = await factory.CreateUserAsync();
        var backend = await Track("Backend");

        var update = await user.Client.PutJsonAsync("/api/v1/users/me", new
        {
            firstName = "Mona",
            lastName = "Ali",
            summary = "Backend student",
            availability = "Busy",
            trackId = backend.Id,
            isStudent = true,
            university = "Cairo University",
            faculty = "Computers and AI",
            graduationYear = 2027,
            phoneNumber = "+20 100 123 4567"
        });
        update.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await user.Client.PutJsonAsync("/api/v1/users/me/education", new
        {
            entries = new[] { new { institution = "Cairo University", degree = "BSc", startDate = "2023-09-01", endDate = "2027-06-30" } }
        });
        await user.Client.PutJsonAsync("/api/v1/users/me/certificates", new
        {
            entries = new[] { new { name = "AZ-204", issuer = "Microsoft", credentialUrl = "https://learn.microsoft.com/cert/1" } }
        });
        (await user.Client.PutJsonAsync("/api/v1/users/me/social-links", new
        {
            links = new[] { new { platform = "GitHub", url = "https://github.com/mona" }, new { platform = "LinkedIn", url = "https://linkedin.com/in/mona" } }
        })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var me = await (await user.Client.GetAsync("/api/v1/users/me")).ReadAsync<MyProfileResponse>();
        me.Account.Email.ShouldBe(user.Email);
        me.Account.PhoneNumber.ShouldBe("+20 100 123 4567");
        me.Account.Roles.ShouldBe(["User"]);
        me.Profile.Track!.Name.ShouldBe("Backend");
        me.Profile.Availability.ShouldBe(UserAvailability.Busy);
        me.Profile.Education.ShouldHaveSingleItem().Institution.ShouldBe("Cairo University");
        me.Profile.Certificates.ShouldHaveSingleItem().Name.ShouldBe("AZ-204");
        me.Profile.SocialLinks.Count.ShouldBe(2);

        // Public view (anonymous, by id and by username) has no email or phone anywhere in the JSON
        foreach (var url in new[] { $"/api/v1/users/{user.Id}", $"/api/v1/users/by-username/{user.UserName.ToUpperInvariant()}" })
        {
            var response = await factory.CreateClient().GetAsync(url);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            var json = await response.Content.ReadAsStringAsync();
            json.ShouldNotContain(user.Email);
            json.ShouldNotContain("100 123 4567");
            json.ShouldContain("Cairo University");
        }

        // Replacing a section with the same platform again works (old rows are removed first)
        (await user.Client.PutJsonAsync("/api/v1/users/me/social-links", new
        {
            links = new[] { new { platform = "GitHub", url = "https://github.com/mona-ali" } }
        })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var after = await (await user.Client.GetAsync("/api/v1/users/me")).ReadAsync<MyProfileResponse>();
        after.Profile.SocialLinks.ShouldHaveSingleItem().Url.ShouldBe("https://github.com/mona-ali");
    }

    [Fact]
    public async Task Profile_endpoints_require_sign_in()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync("/api/v1/users/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/users")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = Array.Empty<Guid>() }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unknown_profile_is_not_found()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync($"/api/v1/users/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.GetAsync("/api/v1/users/by-username/nobody_here")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invalid_track_and_skills_are_rejected()
    {
        var user = await factory.CreateUserAsync();

        var badTrack = await user.Client.PutJsonAsync("/api/v1/users/me", new
        {
            firstName = "A", lastName = "B", availability = "Available", trackId = Guid.NewGuid(), isStudent = false
        });
        badTrack.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await badTrack.ErrorCodeAsync()).ShouldBe("User.TrackNotFound");

        var badSkills = await user.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { Guid.NewGuid() } });
        badSkills.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await badSkills.ErrorCodeAsync()).ShouldBe("User.SkillsNotUsable");
    }

    [Fact]
    public async Task Search_finds_users_by_name_and_skill_with_paging()
    {
        var admin = await factory.CreateAdminClientAsync();
        var marker = $"Zed{Guid.NewGuid().ToString("N")[..6]}";
        var skill = await (await admin.PostJsonAsync("/api/v1/catalog/skills", new { name = $"Skill {marker}" })).ReadAsync<CatalogItemResponse>();

        var first = await factory.CreateUserAsync(firstName: marker, lastName: "One");
        var second = await factory.CreateUserAsync(firstName: marker, lastName: "Two");
        await first.Client.PutJsonAsync("/api/v1/users/me/skills", new { skillIds = new[] { skill.Id } });

        var byName = await (await first.Client.GetAsync($"/api/v1/users?search={marker}&pageSize=1"))
            .ReadAsync<PagedResponse<UserSummaryResponse>>();
        byName.TotalCount.ShouldBe(2);
        byName.Items.Count.ShouldBe(1);
        byName.HasNextPage.ShouldBeTrue();

        var bySkill = await (await second.Client.GetAsync($"/api/v1/users?skillId={skill.Id}"))
            .ReadAsync<PagedResponse<UserSummaryResponse>>();
        bySkill.Items.ShouldHaveSingleItem().Id.ShouldBe(first.Id);

        (await first.Client.GetAsync("/api/v1/users?pageSize=1000")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Photo_upload_replaces_and_deletes_the_old_file()
    {
        var user = await factory.CreateUserAsync();

        var first = await (await Upload(user.Client, "/api/v1/users/me/photo", Png, "image/png")).ReadAsync<ProfileImageResponse>();
        var second = await (await Upload(user.Client, "/api/v1/users/me/photo", Png, "image/png")).ReadAsync<ProfileImageResponse>();

        factory.Files.Exists(KeyOf(first.Url)).ShouldBeFalse();
        factory.Files.Exists(KeyOf(second.Url)).ShouldBeTrue();

        var me = await (await user.Client.GetAsync("/api/v1/users/me")).ReadAsync<MyProfileResponse>();
        me.Profile.PhotoUrl.ShouldBe(second.Url);

        (await user.Client.DeleteAsync("/api/v1/users/me/photo")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Files.Exists(KeyOf(second.Url)).ShouldBeFalse();
    }

    [Fact]
    public async Task Photo_upload_rejects_files_that_are_not_images()
    {
        var user = await factory.CreateUserAsync();

        // Claims to be a PNG but isn't
        var fake = await Upload(user.Client, "/api/v1/users/me/banner", "<svg onload=alert(1)>"u8.ToArray(), "image/png");
        fake.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await fake.ErrorCodeAsync()).ShouldBe("User.UnsupportedImage");

        var gif = await Upload(user.Client, "/api/v1/users/me/banner", [0x47, 0x49, 0x46, 0x38], "image/gif");
        gif.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Changing_password_signs_out_and_requires_the_current_one()
    {
        var user = await factory.CreateUserAsync();
        const string newPassword = "N3w!Password";

        var wrong = await user.Client.PutJsonAsync("/api/v1/users/me/password", new { currentPassword = "Wrong!Pass1", newPassword });
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await wrong.ErrorCodeAsync()).ShouldBe("User.InvalidPassword");

        (await user.Client.PutJsonAsync("/api/v1/users/me/password", new { currentPassword = TestAccounts.Password, newPassword }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { emailOrUserName = user.Email, password = TestAccounts.Password }))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await factory.SignInAsync(user.Email, newPassword);
    }

    [Fact]
    public async Task Username_change_rejects_taken_names()
    {
        var first = await factory.CreateUserAsync();
        var second = await factory.CreateUserAsync();

        (await second.Client.PutJsonAsync("/api/v1/users/me/username", new { userName = first.UserName }))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var newName = $"renamed_{Guid.NewGuid().ToString("N")[..8]}";
        (await second.Client.PutJsonAsync("/api/v1/users/me/username", new { userName = newName }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.CreateClient().GetAsync($"/api/v1/users/by-username/{newName}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admin_blocks_and_unblocks_a_user()
    {
        var admin = await factory.CreateAdminClientAsync();
        var target = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();

        (await other.Client.PostJsonAsync($"/api/v1/users/{target.Id}/block", new { reason = "spam" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostJsonAsync($"/api/v1/users/{Guid.NewGuid()}/block", new { reason = "spam" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await admin.PostJsonAsync($"/api/v1/users/{target.Id}/block", new { reason = "spam" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Blocked: hidden publicly and can't sign in
        (await factory.CreateClient().GetAsync($"/api/v1/users/{target.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var login = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { emailOrUserName = target.Email, password = TestAccounts.Password });
        (await login.ErrorCodeAsync()).ShouldBe("User.Blocked");

        (await admin.PostAsync($"/api/v1/users/{target.Id}/unblock", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.CreateClient().GetAsync($"/api/v1/users/{target.Id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task<CatalogItemResponse> Track(string name)
    {
        var tracks = await (await factory.CreateClient().GetAsync($"/api/v1/catalog/tracks?search={name}"))
            .ReadAsync<PagedResponse<CatalogItemResponse>>();
        return tracks.Items.First(t => t.Name == name);
    }

    private static Task<HttpResponseMessage> Upload(HttpClient client, string url, byte[] bytes, string contentType)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        var form = new MultipartFormDataContent { { file, "file", "upload.bin" } };
        return client.PutAsync(url, form);
    }

    private static string KeyOf(string url) => url["https://files.test/".Length..];
}
