using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Domain.Moderation;

namespace Freeqy.Api.IntegrationTests.Moderation;

[Collection(ApiCollection.Name)]
public sealed class ReportEndpointsTests(FreeqyApiFactory factory)
{
    private const string EndorsementText = "Built the whole payment flow and kept the team on track.";
    private readonly MessagingScenario _s = new(factory);

    private sealed record IdResponse(Guid Id);

    // ---------- Happy paths, one per target type ----------

    [Fact]
    public async Task A_user_reports_another_user()
    {
        var reporter = await factory.CreateUserAsync();
        var target = await factory.CreateUserAsync("Sam", "Spammer");

        var response = await ReportScenario.Send(reporter.Client, "User", target.Id, "Harassment", "Keeps messaging me.");
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var raw = await response.Content.ReadAsStringAsync();
        raw.ShouldNotContain(target.Email, Case.Insensitive);
        var id = (await response.ReadAsync<IdResponse>()).Id;

        var stored = await ReportScenario.Stored(factory, id);
        (stored.ReporterId, stored.TargetType, stored.TargetId, stored.TargetOwnerId, stored.Reason, stored.Status)
            .ShouldBe((reporter.Id, ReportTargetType.User, target.Id, (Guid?)target.Id, ReportReason.Harassment, ReportStatus.Open));
        stored.Snapshot.ShouldNotBeNull().ShouldStartWith($"Sam Spammer (@{target.UserName})");
        stored.Details.ShouldBe("Keeps messaging me.");
    }

    [Fact]
    public async Task A_user_reports_a_public_project_and_the_owner_is_recorded()
    {
        var owner = await factory.CreateUserAsync();
        var reporter = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner);

        var id = await ReportScenario.Report(reporter, "Project", projectId, "Scam");

        var stored = await ReportScenario.Stored(factory, id);
        (stored.TargetType, stored.TargetId, stored.TargetOwnerId).ShouldBe((ReportTargetType.Project, projectId, (Guid?)owner.Id));
        stored.Snapshot.ShouldNotBeNull().ShouldStartWith("Project ");
    }

    [Fact]
    public async Task A_team_owned_project_report_is_owned_by_the_team_owner()
    {
        var teamOwner = await factory.CreateUserAsync();
        var reporter = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(teamOwner);
        var projectId = await _s.CreateProject(teamOwner, teamId: teamId);

        var id = await ReportScenario.Report(reporter, "Project", projectId);

        (await ReportScenario.Stored(factory, id)).TargetOwnerId.ShouldBe(teamOwner.Id);
    }

    [Fact]
    public async Task A_user_reports_a_public_team()
    {
        var owner = await factory.CreateUserAsync();
        var reporter = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);

        var id = await ReportScenario.Report(reporter, "Team", teamId, "Inappropriate");

        var stored = await ReportScenario.Stored(factory, id);
        (stored.TargetType, stored.TargetOwnerId).ShouldBe((ReportTargetType.Team, (Guid?)owner.Id));
        stored.Snapshot.ShouldNotBeNull().ShouldStartWith("Team ");
    }

    [Fact]
    public async Task A_participant_reports_a_message_in_their_dm()
    {
        var sender = await factory.CreateUserAsync();
        var reporter = await factory.CreateUserAsync();
        var dm = await MessagingScenario.StartDm(sender, reporter);
        var message = await MessagingScenario.Post(sender, dm, "Buy cheap followers here");

        var id = await ReportScenario.Report(reporter, "Message", message.Id);

        var stored = await ReportScenario.Stored(factory, id);
        (stored.TargetType, stored.TargetId, stored.TargetOwnerId, stored.Snapshot)
            .ShouldBe((ReportTargetType.Message, message.Id, (Guid?)sender.Id, "Buy cheap followers here"));
    }

    [Fact]
    public async Task The_endorsed_user_and_outsiders_report_a_publicly_shown_endorsement()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, EndorsementText);

        // Pending: the endorsed user can report it, an outsider can't see it
        var mine = await ReportScenario.Report(member, "Endorsement", endorsementId, "Inappropriate");
        var stored = await ReportScenario.Stored(factory, mine);
        (stored.TargetOwnerId, stored.Snapshot).ShouldBe(((Guid?)owner.Id, EndorsementText));

        (await member.Client.PostAsync($"/api/v1/endorsements/{endorsementId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await ReportScenario.Report(outsider, "Endorsement", endorsementId, "Spam");
    }

    [Fact]
    public async Task Anyone_reports_a_live_showcase_by_its_project_id()
    {
        var owner = await factory.CreateUserAsync();
        var reporter = await factory.CreateUserAsync();
        var projectId = await PublishedShowcase(owner);

        var id = await ReportScenario.Report(reporter, "Showcase", projectId, "Impersonation");

        var stored = await ReportScenario.Stored(factory, id);
        (stored.TargetType, stored.TargetId, stored.TargetOwnerId).ShouldBe((ReportTargetType.Showcase, projectId, (Guid?)owner.Id));
        stored.Snapshot.ShouldBe("A study planner\n\nPlans your week around exams.");
    }

    [Fact]
    public async Task A_member_reports_an_unpublished_showcase_of_their_project()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        await WriteShowcase(owner, projectId);

        await ReportScenario.Report(member, "Showcase", projectId);
    }

    // ---------- Validation and rules ----------

    [Fact]
    public async Task Other_without_details_is_400()
    {
        var reporter = await factory.CreateUserAsync();
        var target = await factory.CreateUserAsync();

        var response = await ReportScenario.Send(reporter.Client, "User", target.Id, "Other", "   ");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReportScenario.Send(reporter.Client, "User", target.Id, "Other", "Fake identity")).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Invalid_body_is_400()
    {
        var reporter = await factory.CreateUserAsync();

        (await ReportScenario.Send(reporter.Client, "User", Guid.Empty)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReportScenario.Send(reporter.Client, "User", reporter.Id, details: new string('x', Report.DetailsMaxLength + 1)))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Reporting_yourself_or_your_own_content_is_400()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner);

        var self = await ReportScenario.Send(owner.Client, "User", owner.Id);
        self.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await self.ErrorCodeAsync()).ShouldBe(ReportErrors.CannotReportSelf.Code);
        (await ReportScenario.Send(owner.Client, "Project", projectId)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_second_open_report_on_the_same_target_is_409()
    {
        var reporter = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var target = await factory.CreateUserAsync();
        await ReportScenario.Report(reporter, "User", target.Id);

        var again = await ReportScenario.Send(reporter.Client, "User", target.Id, "Harassment");

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe(ReportErrors.AlreadyReported.Code);
        // Another reporter can still report it
        await ReportScenario.Report(other, "User", target.Id);
    }

    [Fact]
    public async Task Anonymous_is_401()
    {
        var target = await factory.CreateUserAsync();

        (await ReportScenario.Send(factory.CreateClient(), "User", target.Id)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await factory.CreateClient().GetAsync("/api/v1/reports/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ---------- Things the reporter can't see are 404 ----------

    [Fact]
    public async Task Unknown_targets_are_404()
    {
        var reporter = await factory.CreateUserAsync();

        foreach (var type in new[] { "User", "Project", "Team", "Message", "Endorsement", "Showcase" })
        {
            var response = await ReportScenario.Send(reporter.Client, type, Guid.NewGuid());
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, type);
            (await response.ErrorCodeAsync()).ShouldBe(ReportErrors.TargetNotFound.Code);
        }
    }

    [Fact]
    public async Task A_private_project_or_team_the_reporter_is_not_in_is_404()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, visibility: "Private", join: member);
        var teamResponse = await owner.Client.PostJsonAsync("/api/v1/teams", new { name = $"Team {Guid.NewGuid():N}"[..20], visibility = "Private" });
        var teamId = (await teamResponse.ReadAsync<IdResponse>()).Id;

        (await ReportScenario.Send(outsider.Client, "Project", projectId)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ReportScenario.Send(outsider.Client, "Team", teamId)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // A member of the private project can report it
        await ReportScenario.Report(member, "Project", projectId);
    }

    [Fact]
    public async Task A_message_in_a_conversation_the_reporter_is_not_in_is_404()
    {
        var a = await factory.CreateUserAsync();
        var b = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var message = await MessagingScenario.Post(a, await MessagingScenario.StartDm(a, b), "Private chat");

        (await ReportScenario.Send(outsider.Client, "Message", message.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Someone_elses_pending_endorsement_is_404()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, EndorsementText);

        (await ReportScenario.Send(outsider.Client, "Endorsement", endorsementId)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_unpublished_showcase_is_404_for_outsiders()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active");
        await WriteShowcase(owner, projectId);

        (await ReportScenario.Send(outsider.Client, "Showcase", projectId)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Mine ----------

    [Fact]
    public async Task Mine_lists_only_the_callers_reports_newest_first_without_admin_fields()
    {
        var reporter = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var first = await factory.CreateUserAsync();
        var second = await factory.CreateUserAsync();
        var older = await ReportScenario.Report(reporter, "User", first.Id);
        var newer = await ReportScenario.Report(reporter, "User", second.Id, "Other", "Fake profile");
        await ReportScenario.Report(other, "User", first.Id);

        var response = await reporter.Client.GetAsync("/api/v1/reports/mine");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync();
        foreach (var hidden in new[] { "adminNote", "action", "reviewer", "targetOwner", "snapshot", first.Email, second.Email })
            raw.ShouldNotContain(hidden, Case.Insensitive);

        var mine = await ReportScenario.Mine(reporter);
        mine.TotalCount.ShouldBe(2);
        mine.Items.Select(r => r.Id).ShouldBe([newer, older]);
        var latest = mine.Items[0];
        (latest.TargetType, latest.TargetId, latest.Reason, latest.Details, latest.Status, latest.ClosedAt)
            .ShouldBe((ReportTargetType.User, second.Id, ReportReason.Other, "Fake profile", ReportStatus.Open, (DateTime?)null));

        (await ReportScenario.Mine(reporter, "status=Resolved")).Items.ShouldBeEmpty();
        (await ReportScenario.Mine(reporter, "status=Open&page=2&pageSize=1")).Items.ShouldHaveSingleItem().Id.ShouldBe(older);
    }

    // ---------- Helpers ----------

    private static async Task WriteShowcase(TestAccount owner, Guid projectId)
    {
        var response = await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/showcase",
            new { summary = "A study planner", body = "Plans your week around exams." });
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private async Task<Guid> PublishedShowcase(TestAccount owner)
    {
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active");
        await WriteShowcase(owner, projectId);
        (await owner.Client.PostAsync($"/api/v1/projects/{projectId}/showcase/publish", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Phase3Scenario.SetStatus(owner, projectId, "Completed");
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.OK);
        return projectId;
    }
}
