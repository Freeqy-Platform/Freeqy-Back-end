using System.Net;
using Freeqy.Api.IntegrationTests.Endorsements;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Notifications;

namespace Freeqy.Api.IntegrationTests.Admin;

[Collection(ApiCollection.Name)]
public sealed class AdminReportsTests(FreeqyApiFactory factory)
{
    private const string EndorsementText = "Built the whole payment flow and kept the team on track.";

    // ---------- Queue and details ----------

    [Fact]
    public async Task Reports_on_the_same_target_are_one_group_in_the_queue()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var first = await factory.CreateUserAsync();
        var second = await factory.CreateUserAsync();
        var projectId = await new MessagingScenario(factory).CreateProject(owner);

        var firstReport = await AdminScenario.Report(first, "Project", projectId, "Spam");
        var secondReport = await AdminScenario.Report(second, "Project", projectId, "Other", "Fake job ads in the description");

        var group = (await AdminScenario.Queue(admin, "targetType=Project")).Items.Single(g => g.TargetId == projectId);
        (group.TargetType, group.ReportCount, group.LatestReportId, group.LatestStatus)
            .ShouldBe((ReportTargetType.Project, 2, secondReport, ReportStatus.Open));
        group.Reasons.ShouldBe([ReportReason.Spam, ReportReason.Other]);
        group.TargetOwner.ShouldNotBeNull().Id.ShouldBe(owner.Id);
        group.TargetOwner.Email.ShouldBe(owner.Email);
        group.FirstReportedAt.ShouldBeLessThanOrEqualTo(group.LatestReportedAt);

        // Reason filter applies before grouping
        (await AdminScenario.Queue(admin, "reason=Other")).Items.Single(g => g.TargetId == projectId).ReportCount.ShouldBe(1);
        (await AdminScenario.Queue(admin, "targetType=Team")).Items.ShouldNotContain(g => g.TargetId == projectId);

        var details = await AdminScenario.Details(admin, firstReport);
        (details.Id, details.TargetType, details.TargetId, details.Reason, details.Status)
            .ShouldBe((firstReport, ReportTargetType.Project, projectId, ReportReason.Spam, ReportStatus.Open));
        details.Reporter.ShouldNotBeNull().Email.ShouldBe(first.Email);
        details.TargetOwner.ShouldNotBeNull().Id.ShouldBe(owner.Id);
        details.Snapshot.ShouldNotBeNullOrEmpty();
        details.OtherReports.ShouldHaveSingleItem().Id.ShouldBe(secondReport);
        (details.Target.Exists, details.Target.IsSuspended, details.Target.IsDeleted).ShouldBe((true, false, false));

        // Review
        (await admin.PostAsync($"/api/v1/admin/reports/{firstReport}/review", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var reviewed = await AdminScenario.Details(admin, firstReport);
        reviewed.Status.ShouldBe(ReportStatus.InReview);
        reviewed.Reviewer.ShouldNotBeNull().Email.ShouldBe(FreeqyApiFactory.AdminEmail);
        reviewed.ReviewStartedAt.ShouldNotBeNull();

        // Dismissing one closes every open report on the target
        (await AdminScenario.Dismiss(admin, firstReport, "Looks fine")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await AdminScenario.Queue(admin)).Items.ShouldNotContain(g => g.TargetId == projectId);
        var dismissed = (await AdminScenario.Queue(admin, "status=Dismissed")).Items.Single(g => g.TargetId == projectId);
        dismissed.ReportCount.ShouldBe(2);
        var closed = await AdminScenario.Details(admin, secondReport);
        (closed.Status, closed.AdminNote).ShouldBe((ReportStatus.Dismissed, "Looks fine"));
        closed.ClosedBy.ShouldNotBeNull().Email.ShouldBe(FreeqyApiFactory.AdminEmail);

        // Closing twice
        (await AdminScenario.Dismiss(admin, firstReport)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var again = await AdminScenario.Resolve(admin, secondReport, "None");
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe("Report.AlreadyClosed");
        (await admin.PostAsync($"/api/v1/admin/reports/{firstReport}/review", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // The project wasn't touched
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unknown_reports_are_404()
    {
        var admin = await factory.CreateAdminClientAsync();
        var id = Guid.NewGuid();
        (await admin.GetAsync($"/api/v1/admin/reports/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.PostAsync($"/api/v1/admin/reports/{id}/review", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await AdminScenario.Resolve(admin, id, "None")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await AdminScenario.Dismiss(admin, id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---------- Resolve ----------

    [Fact]
    public async Task Removing_a_message_deletes_it_and_notifies_the_reporter_and_the_sender()
    {
        var admin = await factory.CreateAdminClientAsync();
        var sender = await factory.CreateUserAsync("Sami", "Sender");
        var reporter = await factory.CreateUserAsync("Rana", "Reporter");
        var conversationId = await MessagingScenario.StartDm(sender, reporter);
        var message = await MessagingScenario.Post(sender, conversationId, "Buy cheap followers now");

        var reportId = await AdminScenario.Report(reporter, "Message", message.Id, "Spam");
        (await AdminScenario.Details(admin, reportId)).Snapshot.ShouldNotBeNull().ShouldContain("cheap followers");

        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent", "Secret admin remark");

        var seen = (await MessagingScenario.Messages(reporter, conversationId)).Items.Single(m => m.Id == message.Id);
        (seen.IsDeleted, seen.Content).ShouldBe((true, null));
        var details = await AdminScenario.Details(admin, reportId);
        (details.Status, details.Action, details.Target.IsDeleted).ShouldBe((ReportStatus.Resolved, ReportAction.RemoveContent, true));

        var resolved = (await NotificationsScenario.List(reporter)).Items.First(n => n.Type == NotificationType.ReportResolved);
        resolved.ReportId.ShouldBe(reportId);
        resolved.Body.ShouldNotContain("Secret admin remark");
        resolved.Title.ShouldNotContain("Secret admin remark");

        var removed = (await NotificationsScenario.List(sender)).Items.First(n => n.Type == NotificationType.ContentRemoved);
        removed.ReportId.ShouldBe(reportId);
        removed.Body.ShouldNotContain("Secret admin remark");
        removed.Body.ShouldNotContain(reporter.UserName);
    }

    [Fact]
    public async Task Removing_an_endorsement_deletes_it()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var member = await factory.CreateUserAsync("Mona", "Member");
        var projectId = await Phase3Scenario.CreateProject(factory, owner, status: "Active", join: member);
        var endorsementId = await Phase3Scenario.Endorse(owner, projectId, member, EndorsementText);

        var reportId = await AdminScenario.Report(member, "Endorsement", endorsementId, "Inappropriate");
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        (await member.Client.GetAsync($"/api/v1/endorsements/{endorsementId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.GetAsync($"/api/v1/endorsements/{endorsementId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await AdminScenario.Details(admin, reportId)).Target.Exists.ShouldBeFalse();
        (await NotificationsScenario.List(owner)).Items.ShouldContain(n => n.Type == NotificationType.ContentRemoved && n.ReportId == reportId);
    }

    [Fact]
    public async Task Removing_a_showcase_unpublishes_it()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync("Omar", "Owner");
        var reporter = await factory.CreateUserAsync();
        var projectId = await AdminScenario.LiveShowcase(factory, owner);

        var reportId = await AdminScenario.Report(reporter, "Showcase", projectId, "Scam");
        (await AdminScenario.Details(admin, reportId)).Target.IsPublished.ShouldBe(true);
        await AdminScenario.ResolveOk(admin, reportId, "RemoveContent");

        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}/showcase")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await AdminScenario.Details(admin, reportId)).Target.IsPublished.ShouldBe(false);
        // The project itself stays public
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Resolving_one_report_resolves_every_open_report_on_the_target()
    {
        var admin = await factory.CreateAdminClientAsync();
        var owner = await factory.CreateUserAsync();
        var first = await factory.CreateUserAsync();
        var second = await factory.CreateUserAsync();
        var projectId = await new MessagingScenario(factory).CreateProject(owner);
        var firstReport = await AdminScenario.Report(first, "Project", projectId);
        var secondReport = await AdminScenario.Report(second, "Project", projectId, "Scam");

        await AdminScenario.ResolveOk(admin, firstReport, "None");

        var other = await AdminScenario.Details(admin, secondReport);
        (other.Status, other.Action).ShouldBe((ReportStatus.Resolved, ReportAction.None));
        (await NotificationsScenario.List(second)).Items.ShouldContain(n => n.Type == NotificationType.ReportResolved && n.ReportId == secondReport);
        // Action None removes nothing
        (await NotificationsScenario.List(owner)).Items.ShouldNotContain(n => n.Type == NotificationType.ContentRemoved);
        (await factory.CreateClient().GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Block_user_action_blocks_the_owners_account()
    {
        var admin = await factory.CreateAdminClientAsync();
        var offender = await factory.CreateUserAsync("Olly", "Offender");
        var reporter = await factory.CreateUserAsync();

        var reportId = await AdminScenario.Report(reporter, "User", offender.Id, "Harassment");

        // A user has no content to remove
        var unsupported = await AdminScenario.Resolve(admin, reportId, "RemoveContent");
        unsupported.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await unsupported.ErrorCodeAsync()).ShouldBe("Report.ActionNotSupported");
        (await AdminScenario.Details(admin, reportId)).Status.ShouldBe(ReportStatus.Open);

        await AdminScenario.ResolveOk(admin, reportId, "BlockUser");

        var details = await AdminScenario.User(admin, offender.Id);
        details.IsBlocked.ShouldBeTrue();
        details.BlockReason.ShouldBe("Report: Harassment");
        var signIn = await factory.CreateClient().PostJsonAsync("/api/v1/auth/login", new { emailOrUserName = offender.Email, password = TestAccounts.Password });
        signIn.IsSuccessStatusCode.ShouldBeFalse();
        (await factory.CreateClient().GetAsync($"/api/v1/users/by-username/{offender.UserName}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await AdminScenario.Details(admin, reportId)).Action.ShouldBe(ReportAction.BlockUser);
    }

    [Fact]
    public async Task Admins_cant_be_blocked_through_a_report()
    {
        var admin = await factory.CreateAdminClientAsync();
        var reporter = await factory.CreateUserAsync();
        var adminId = (await AdminScenario.Users(admin, $"search={Uri.EscapeDataString(FreeqyApiFactory.AdminEmail)}")).Items.Single().Id;

        var reportId = await AdminScenario.Report(reporter, "User", adminId, "Impersonation");
        var response = await AdminScenario.Resolve(admin, reportId, "BlockUser");
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.ErrorCodeAsync()).ShouldBe("User.CannotBlockAdmin");
        (await AdminScenario.Details(admin, reportId)).Status.ShouldBe(ReportStatus.Open);

        // Cleanup so the admin isn't left with an open report
        (await AdminScenario.Dismiss(admin, reportId)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }
}
