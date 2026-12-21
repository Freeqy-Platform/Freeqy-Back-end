using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Account;
using Freeqy.Domain.Users;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Account;

[Collection(ApiCollection.Name)]
public sealed class AccountEndpointsTests(FreeqyApiFactory factory)
{
    private const string Deletion = "/api/v1/users/me/deletion";
    private const string Export = "/api/v1/users/me/export";

    private sealed record IdResponse(Guid Id);

    private static string Unique(string prefix) => $"{prefix} {Guid.NewGuid().ToString("N")[..8]}";

    private async Task<Guid> CatalogItem(string list)
    {
        var admin = await factory.CreateAdminClientAsync();
        return (await (await admin.PostJsonAsync($"/api/v1/catalog/{list}", new { name = Unique(list) })).ReadAsync<IdResponse>()).Id;
    }

    private async Task<Guid> CreateProject(TestAccount owner)
    {
        var body = new
        {
            name = Unique("Project"),
            description = "Graduation project",
            visibility = "Public",
            categoryId = await CatalogItem("categories"),
            technologyIds = new[] { await CatalogItem("technologies") }
        };
        var response = await owner.Client.PostJsonAsync("/api/v1/projects", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    private static async Task<Guid> CreateTeam(TestAccount owner) =>
        (await (await owner.Client.PostJsonAsync("/api/v1/teams", new { name = Unique("Team"), visibility = "Public" }))
            .ReadAsync<IdResponse>()).Id;

    private static async Task JoinTeam(TestAccount owner, Guid teamId, TestAccount user)
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/invitations", new { userId = user.Id, role = "Member" }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/teams/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task JoinProject(TestAccount owner, Guid projectId, TestAccount user)
    {
        var invitationId = (await (await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/invitations", new { userId = user.Id, role = "Member" }))
            .ReadAsync<IdResponse>()).Id;
        (await user.Client.PostAsync($"/api/v1/projects/invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<AccountDeletionStatusResponse> RequestDeletion(TestAccount user, object body)
    {
        var response = await user.Client.PostJsonAsync(Deletion, body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<AccountDeletionStatusResponse>();
    }

    private async Task<HttpStatusCode> LoginStatus(string emailOrUserName, string password) =>
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { emailOrUserName, password })).StatusCode;

    // ---------- Auth ----------

    [Fact]
    public async Task Every_endpoint_needs_a_signed_in_user()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync(Deletion)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"{Deletion}/code", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync(Deletion, new { password = TestAccounts.Password })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync(Deletion)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync(Export)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Request / cancel ----------

    [Fact]
    public async Task A_wrong_or_missing_password_is_refused_with_400()
    {
        var user = await factory.CreateUserAsync();

        var wrong = await user.Client.PostJsonAsync(Deletion, new { password = "Wr0ng!Pass" });
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await wrong.ErrorCodeAsync()).ShouldBe("User.InvalidPassword");

        (await user.Client.PostJsonAsync(Deletion, new { })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await (await user.Client.GetAsync(Deletion)).ReadAsync<AccountDeletionStatusResponse>()).IsPending.ShouldBeFalse();
    }

    [Fact]
    public async Task The_right_password_schedules_the_deletion_in_14_days_emails_and_still_allows_signing_in()
    {
        var user = await factory.CreateUserAsync();

        var status = await RequestDeletion(user, new { password = TestAccounts.Password });

        status.IsPending.ShouldBeTrue();
        status.HasPassword.ShouldBeTrue();
        status.ScheduledFor!.Value.ShouldBe(DateTime.UtcNow + User.DeletionGracePeriod, TimeSpan.FromMinutes(1));
        factory.Emails.Last(user.Email, "scheduled for deletion").ShouldNotBeNull();

        // Asking again keeps the first date
        (await RequestDeletion(user, new { password = TestAccounts.Password })).ScheduledFor.ShouldBe(status.ScheduledFor);

        // A pending account can still sign in (to cancel)
        (await LoginStatus(user.Email, TestAccounts.Password)).ShouldBe(HttpStatusCode.OK);
        var me = await (await user.Client.GetAsync(Deletion)).ReadAsync<AccountDeletionStatusResponse>();
        (me.IsPending, me.ScheduledFor).ShouldBe((true, status.ScheduledFor));
    }

    [Fact]
    public async Task Cancelling_stops_the_deletion_and_a_second_cancel_is_409()
    {
        var user = await factory.CreateUserAsync();
        await RequestDeletion(user, new { password = TestAccounts.Password });

        (await user.Client.DeleteAsync(Deletion)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Emails.Last(user.Email, "deletion was cancelled").ShouldNotBeNull();
        (await (await user.Client.GetAsync(Deletion)).ReadAsync<AccountDeletionStatusResponse>()).IsPending.ShouldBeFalse();

        var again = await user.Client.DeleteAsync(Deletion);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe("User.DeletionNotRequested");
    }

    [Fact]
    public async Task Owners_of_a_project_or_a_team_get_409()
    {
        var projectOwner = await factory.CreateUserAsync();
        await CreateProject(projectOwner);
        var refused = await projectOwner.Client.PostJsonAsync(Deletion, new { password = TestAccounts.Password });
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.ErrorCodeAsync()).ShouldBe("User.OwnsProjectsOrTeams");

        var teamOwner = await factory.CreateUserAsync();
        await CreateTeam(teamOwner);
        var refusedTeam = await teamOwner.Client.PostJsonAsync(Deletion, new { password = TestAccounts.Password });
        refusedTeam.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refusedTeam.ErrorCodeAsync()).ShouldBe("User.OwnsProjectsOrTeams");
    }

    [Fact]
    public async Task An_account_without_a_password_confirms_with_an_emailed_code()
    {
        var user = await factory.CreateUserAsync();

        // An account with a password can't ask for a code
        (await user.Client.PostAsync($"{Deletion}/code", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // Turn it into an OAuth-only account
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var entity = (await users.FindByIdAsync(user.Id.ToString()))!;
            (await users.RemovePasswordAsync(entity)).Succeeded.ShouldBeTrue();
        }

        (await (await user.Client.GetAsync(Deletion)).ReadAsync<AccountDeletionStatusResponse>()).HasPassword.ShouldBeFalse();
        (await user.Client.PostAsync($"{Deletion}/code", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var html = WebUtility.HtmlDecode(factory.Emails.Last(user.Email, "deletion code").Html);
        var code = Regex.Match(html, @">(\d{6})</span>").Groups[1].Value;
        code.Length.ShouldBe(6);

        var wrongCode = code == "000000" ? "111111" : "000000";
        var wrong = await user.Client.PostJsonAsync(Deletion, new { code = wrongCode });
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await wrong.ErrorCodeAsync()).ShouldBe("Account.InvalidDeletionCode");

        (await RequestDeletion(user, new { code })).IsPending.ShouldBeTrue();
    }

    // ---------- Processing ----------

    [Fact]
    public async Task When_the_grace_period_ends_the_account_is_anonymized_and_its_memberships_end()
    {
        var owner = await factory.CreateUserAsync();
        var user = await factory.CreateUserAsync("Leaving", "Person");
        var teamId = await CreateTeam(owner);
        var projectId = await CreateProject(owner);
        await JoinTeam(owner, teamId, user);
        await JoinProject(owner, projectId, user);
        (await user.Client.PutAsync($"/api/v1/users/me/blocks/{owner.Id}", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var status = await RequestDeletion(user, new { password = TestAccounts.Password });

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();

            // Not due yet: nothing happens
            await sender.Send(new ProcessDueAccountDeletionsCommand(status.ScheduledFor!.Value.AddMinutes(-1), 500));
            (await LoginStatus(user.Email, TestAccounts.Password)).ShouldBe(HttpStatusCode.OK);

            var deleted = await sender.Send(new ProcessDueAccountDeletionsCommand(status.ScheduledFor!.Value.AddMinutes(1), 500));
            deleted.IsSuccess.ShouldBeTrue();
            deleted.Value.ShouldBeGreaterThanOrEqualTo(1);
        }

        // The access token issued before the deletion stops working at once
        (await user.Client.GetAsync("/api/v1/users/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // Can't sign in, the profile is gone
        (await LoginStatus(user.Email, TestAccounts.Password)).ShouldBe(HttpStatusCode.Unauthorized);
        (await LoginStatus(user.UserName, TestAccounts.Password)).ShouldBe(HttpStatusCode.Unauthorized);
        (await factory.CreateClient().GetAsync($"/api/v1/users/{user.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.CreateClient().GetAsync($"/api/v1/users/by-username/{user.UserName}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        factory.Emails.Last(user.Email, "was deleted").ShouldNotBeNull();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var row = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            (row.FirstName, row.LastName, row.Email, row.PhoneNumber, row.PasswordHash).ShouldBe(("Deleted", "user", null, null, null));
            row.UserName.ShouldBe($"deleted-{user.Id:N}");
            row.AccountDeletedAt.ShouldNotBeNull();

            (await db.TeamMembers.AnyAsync(m => m.UserId == user.Id)).ShouldBeFalse();
            (await db.ProjectMembers.AnyAsync(m => m.UserId == user.Id)).ShouldBeFalse();
            (await db.UserBlocks.AnyAsync(b => b.BlockerId == user.Id || b.BlockedId == user.Id)).ShouldBeFalse();
            (await db.Notifications.AnyAsync(n => n.RecipientId == user.Id)).ShouldBeFalse();
            (await db.RefreshTokens.AnyAsync(t => t.UserId == user.Id)).ShouldBeFalse();
            (await db.TeamMembers.AnyAsync(m => m.UserId == owner.Id && m.TeamId == teamId)).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task While_a_deletion_is_pending_the_user_cant_take_ownership()
    {
        var owner = await factory.CreateUserAsync();
        var user = await factory.CreateUserAsync();
        var teamId = await CreateTeam(owner);
        await JoinTeam(owner, teamId, user);
        await RequestDeletion(user, new { password = TestAccounts.Password });

        var team = await user.Client.PostJsonAsync("/api/v1/teams", new { name = Unique("Team"), visibility = "Public" });
        team.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await team.ErrorCodeAsync()).ShouldBe("User.DeletionPending");

        var project = await user.Client.PostJsonAsync("/api/v1/projects", new
        {
            name = Unique("Project"),
            description = "Graduation project",
            visibility = "Public",
            categoryId = await CatalogItem("categories"),
            technologyIds = new[] { await CatalogItem("technologies") }
        });
        project.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await project.ErrorCodeAsync()).ShouldBe("User.DeletionPending");

        var transfer = await owner.Client.PostJsonAsync($"/api/v1/teams/{teamId}/transfer-ownership", new { newOwnerId = user.Id });
        transfer.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await transfer.ErrorCodeAsync()).ShouldBe("User.DeletionPending");
    }

    [Fact]
    public async Task An_owner_whose_deletion_falls_due_has_it_cancelled_and_is_told()
    {
        var owner = await factory.CreateUserAsync();
        await CreateTeam(owner);

        DateTime scheduledFor;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            // Pending from before they owned anything (the API refuses both orders now)
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var row = await db.Users.SingleAsync(u => u.Id == owner.Id);
            row.RequestDeletion(DateTime.UtcNow).IsSuccess.ShouldBeTrue();
            scheduledFor = row.DeletionScheduledFor!.Value;
            await db.SaveChangesAsync();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            (await sender.Send(new ProcessDueAccountDeletionsCommand(scheduledFor.AddMinutes(1), 500))).IsSuccess.ShouldBeTrue();
        }

        (await LoginStatus(owner.Email, TestAccounts.Password)).ShouldBe(HttpStatusCode.OK);
        (await (await owner.Client.GetAsync(Deletion)).ReadAsync<AccountDeletionStatusResponse>()).IsPending.ShouldBeFalse();
        factory.Emails.Last(owner.Email, "deletion was cancelled").ShouldNotBeNull();
    }

    // ---------- Export ----------

    [Fact]
    public async Task Export_downloads_the_users_data_once_an_hour()
    {
        var owner = await factory.CreateUserAsync();
        var user = await factory.CreateUserAsync("Export", "Me");
        var projectId = await CreateProject(owner);
        await JoinProject(owner, projectId, user);

        var response = await user.Client.GetAsync(Export);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition.FileName!.Trim('"').ShouldBe($"freeqy-export-{DateTime.UtcNow:yyyy-MM-dd}.json");

        var raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain(owner.Email, Case.Insensitive);
        using var json = JsonDocument.Parse(raw);
        var root = json.RootElement;
        root.GetProperty("profile").GetProperty("userName").GetString().ShouldBe(user.UserName);
        root.GetProperty("account").GetProperty("email").GetString().ShouldBe(user.Email);
        var project = root.GetProperty("projects").EnumerateArray().ShouldHaveSingleItem();
        project.GetProperty("projectId").GetGuid().ShouldBe(projectId);
        project.GetProperty("role").GetString().ShouldBe("Member");
        root.GetProperty("termsAcceptances").GetArrayLength().ShouldBeGreaterThanOrEqualTo(0);

        var again = await user.Client.GetAsync(Export);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe("User.ExportTooSoon");
    }
}
