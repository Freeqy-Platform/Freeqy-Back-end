using System.Net;
using System.Net.Http.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Application.Features.Admin;
using Freeqy.Domain.Projects;

namespace Freeqy.Api.IntegrationTests.Admin;

[Collection(ApiCollection.Name)]
public sealed class AdminStatsAndUsersTests(FreeqyApiFactory factory)
{
    // ---------- Access ----------

    public static TheoryData<string, string> Routes => new()
    {
        { "GET", "/api/v1/admin/stats" },
        { "GET", "/api/v1/admin/users" },
        { "GET", $"/api/v1/admin/users/{Guid.NewGuid()}" },
        { "GET", "/api/v1/admin/reports" },
        { "GET", $"/api/v1/admin/reports/{Guid.NewGuid()}" },
        { "POST", $"/api/v1/admin/reports/{Guid.NewGuid()}/review" },
        { "POST", $"/api/v1/admin/reports/{Guid.NewGuid()}/resolve" },
        { "POST", $"/api/v1/admin/reports/{Guid.NewGuid()}/dismiss" },
        { "POST", $"/api/v1/admin/projects/{Guid.NewGuid()}/unsuspend" },
        { "POST", $"/api/v1/admin/teams/{Guid.NewGuid()}/unsuspend" }
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Admin_routes_need_an_admin(string method, string url)
    {
        HttpRequestMessage Request() => new(new HttpMethod(method), url)
        {
            Content = method == "POST" ? JsonContent.Create(new { action = "None" }) : null
        };

        (await factory.CreateClient().SendAsync(Request())).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var user = await factory.CreateUserAsync();
        (await user.Client.SendAsync(Request())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // ---------- Stats ----------

    [Fact]
    public async Task Stats_count_users_projects_teams_and_reports()
    {
        var admin = await factory.CreateAdminClientAsync();
        var before = await AdminScenario.Stats(admin);

        var owner = await factory.CreateUserAsync();
        var reporter = await factory.CreateUserAsync();
        var projectId = await new MessagingScenario(factory).CreateProject(owner);
        await MessagingScenario.CreateTeam(owner);
        await AdminScenario.Report(reporter, "Project", projectId);

        var after = await AdminScenario.Stats(admin);
        after.Users.Total.ShouldBe(before.Users.Total + 2);
        after.Users.Confirmed.ShouldBe(before.Users.Confirmed + 2);
        after.Users.NewLast7Days.ShouldBe(before.Users.NewLast7Days + 2);
        after.Users.NewLast30Days.ShouldBe(before.Users.NewLast30Days + 2);
        after.Projects.Total.ShouldBe(before.Projects.Total + 1);
        Count(after, ProjectStatus.Planning).ShouldBe(Count(before, ProjectStatus.Planning) + 1);
        after.Projects.ByStatus.Count.ShouldBe(Enum.GetValues<ProjectStatus>().Length);
        after.Teams.Total.ShouldBe(before.Teams.Total + 1);
        after.OpenReports.ShouldBe(before.OpenReports + 1);

        after.SignUpsPerDay.Count.ShouldBe(30);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        after.SignUpsPerDay[^1].Date.ShouldBe(today);
        after.SignUpsPerDay.Select(d => d.Date).ShouldBe(Enumerable.Range(0, 30).Select(i => today.AddDays(i - 29)));
        after.SignUpsPerDay[^1].Count.ShouldBe(before.SignUpsPerDay[^1].Count + 2);

        // Blocking moves the blocked count
        (await admin.PostJsonAsync($"/api/v1/users/{reporter.Id}/block", new { reason = "Spam" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await AdminScenario.Stats(admin)).Users.Blocked.ShouldBe(after.Users.Blocked + 1);
    }

    // ---------- Users ----------

    [Fact]
    public async Task Users_are_searched_and_filtered_with_emails_for_admins()
    {
        var admin = await factory.CreateAdminClientAsync();
        var marker = Guid.NewGuid().ToString("N")[..8];
        var first = await factory.CreateUserAsync($"Zed{marker}", "Alpha");
        var second = await factory.CreateUserAsync($"Zed{marker}", "Beta");

        var found = await AdminScenario.Users(admin, $"search=zed{marker}");
        found.TotalCount.ShouldBe(2);
        found.Items.Select(u => u.Id).ShouldBe([second.Id, first.Id]); // newest first
        var item = found.Items[1];
        (item.Email, item.UserName, item.EmailConfirmed, item.IsBlocked).ShouldBe((first.Email, first.UserName, true, false));
        item.Roles.ShouldBe(["User"]);

        // By email and username
        (await AdminScenario.Users(admin, $"search={Uri.EscapeDataString(first.Email)}")).Items.ShouldHaveSingleItem().Id.ShouldBe(first.Id);
        (await AdminScenario.Users(admin, $"search={second.UserName}")).Items.ShouldHaveSingleItem().Id.ShouldBe(second.Id);

        // Blocked filter
        (await admin.PostJsonAsync($"/api/v1/users/{first.Id}/block", new { reason = "Spam" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await AdminScenario.Users(admin, $"search=zed{marker}&blocked=true")).Items.ShouldHaveSingleItem().Id.ShouldBe(first.Id);
        (await AdminScenario.Users(admin, $"search=zed{marker}&blocked=false")).Items.ShouldHaveSingleItem().Id.ShouldBe(second.Id);
        (await AdminScenario.Users(admin, $"search=zed{marker}&confirmed=false")).Items.ShouldBeEmpty();

        // Role filter
        var admins = await AdminScenario.Users(admin, "role=Admin&pageSize=100");
        admins.Items.ShouldContain(u => u.Email == FreeqyApiFactory.AdminEmail);
        admins.Items.ShouldAllBe(u => u.Roles.Contains("Admin"));
        (await AdminScenario.Users(admin, $"search=zed{marker}&role=Admin")).Items.ShouldBeEmpty();
        (await admin.GetAsync("/api/v1/admin/users?role=Wizard")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task User_details_show_contact_and_moderation_counts()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var reporter = await factory.CreateUserAsync("Rana", "Reporter");
        var scenario = new MessagingScenario(factory);
        var projectId = await scenario.CreateProject(owner);
        await MessagingScenario.CreateTeam(owner);

        await AdminScenario.Report(reporter, "User", owner.Id, "Harassment");
        var closed = await AdminScenario.Report(reporter, "Project", projectId);
        (await AdminScenario.Dismiss(admin, closed)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var details = await AdminScenario.User(admin, owner.Id);
        (details.Id, details.Email, details.FirstName, details.IsBlocked).ShouldBe((owner.Id, owner.Email, "Omar", false));
        details.Counts.ProjectsOwned.ShouldBe(1);
        details.Counts.ProjectMemberships.ShouldBe(1);
        details.Counts.Teams.ShouldBe(1);
        details.Counts.ReportsAgainst.ShouldBe(2);
        details.Counts.OpenReportsAgainst.ShouldBe(1);
        details.OpenReportCount.ShouldBe(1);

        (await AdminScenario.User(admin, reporter.Id)).Counts.ReportsFiled.ShouldBe(2);

        var listed = (await AdminScenario.Users(admin, $"search={owner.UserName}")).Items.ShouldHaveSingleItem();
        listed.OpenReportCount.ShouldBe(1);

        (await admin.GetAsync($"/api/v1/admin/users/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static int Count(AdminStatsResponse stats, ProjectStatus status) =>
        stats.Projects.ByStatus.Single(s => s.Status == status).Count;
}
