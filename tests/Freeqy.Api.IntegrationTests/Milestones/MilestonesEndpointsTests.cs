using System.Net;
using System.Net.Http.Json;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Kanban;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Kanban;
using Freeqy.Application.Features.Milestones;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Projects;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Milestones;

[Collection(ApiCollection.Name)]
public sealed class MilestonesEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    // ---------- Project type and template ----------

    [Fact]
    public async Task A_graduation_project_starts_with_the_template_milestones()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner, type: "Graduation");

        var milestones = await MilestonesScenario.List(owner, projectId);
        milestones.Select(m => m.Title).ShouldBe(["Proposal", "SRS", "Design", "Implementation", "Documentation", "Demo", "Defense"]);
        milestones.ShouldAllBe(m => m.Status == MilestoneStatus.Planned && m.DueDate == null);
        milestones.Select(m => m.Position).ShouldBe([0, 1, 2, 3, 4, 5, 6]);

        var project = await (await owner.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();
        project.Type.ShouldBe(ProjectType.Graduation);
        var listed = await (await owner.Client.GetAsync("/api/v1/projects?mine=true&type=Graduation")).ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        listed.Items.Select(p => p.Id).ShouldContain(projectId);

        // A personal project starts empty, and switching it to Graduation later doesn't add the template
        var personalId = await _s.CreateProject(owner);
        (await MilestonesScenario.List(owner, personalId)).ShouldBeEmpty();
        var personal = await (await owner.Client.GetAsync($"/api/v1/projects/{personalId}")).ReadAsync<ProjectDetailsResponse>();
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{personalId}", new
        {
            name = personal.Name, visibility = "Public", categoryId = personal.Category.Id, type = "Graduation"
        })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await (await owner.Client.GetAsync($"/api/v1/projects/{personalId}")).ReadAsync<ProjectDetailsResponse>()).Type.ShouldBe(ProjectType.Graduation);
        (await MilestonesScenario.List(owner, personalId)).ShouldBeEmpty();
    }

    // ---------- Milestones ----------

    [Fact]
    public async Task Managers_run_the_milestone_flow_and_tasks_count_toward_it()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);

        var milestoneId = await MilestonesScenario.Create(owner, projectId, new
        {
            title = "SRS",
            description = "Requirements",
            dueDate = "2027-01-15",
            deliverables = new[] { new { title = "Document", url = "https://docs.example.com/srs" } }
        });

        // Members can't manage milestones, but link their tasks to them
        (await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/milestones", new { title = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var taskId = await TasksScenario.Create(member, projectId, new { title = "Write use cases" });
        var doneId = await TasksScenario.Create(member, projectId, new { title = "Glossary" });
        foreach (var id in new[] { taskId, doneId })
            (await member.Client.PutJsonAsync($"/api/v1/tasks/{id}/milestone", new { milestoneId })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.PostJsonAsync($"/api/v1/tasks/{doneId}/move", new { status = "Done", position = 0 })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var milestone = await MilestonesScenario.Get(member, milestoneId);
        milestone.Description.ShouldBe("Requirements");
        milestone.DueDate.ShouldBe(new DateOnly(2027, 1, 15));
        milestone.Deliverables.ShouldHaveSingleItem().Url.ShouldBe("https://docs.example.com/srs");
        milestone.TaskCount.ShouldBe(2);
        milestone.DoneTaskCount.ShouldBe(1);
        (await TasksScenario.Get(member, taskId)).MilestoneId.ShouldBe(milestoneId);
        (await TasksScenario.List(member, projectId, $"milestoneId={milestoneId}")).Items.Count.ShouldBe(2);

        // Planned → InProgress → Submitted → ChangesRequested → Submitted → Approved
        await MilestonesScenario.Status(owner, milestoneId, "Start");
        await MilestonesScenario.Status(owner, milestoneId, "Submit");
        var noComment = await owner.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/review", new { approve = false });
        noComment.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noComment.ErrorCodeAsync()).ShouldBe("Milestone.CommentRequired");
        (await owner.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/review", new { approve = false, comment = "Add NFRs" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MilestonesScenario.Get(owner, milestoneId)).Status.ShouldBe(MilestoneStatus.ChangesRequested);
        (await MilestonesScenario.Comments(member, milestoneId)).Items.ShouldHaveSingleItem().Content.ShouldBe("Add NFRs");

        await MilestonesScenario.Status(owner, milestoneId, "Submit");
        (await owner.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/review", new { approve = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var approved = await MilestonesScenario.Get(owner, milestoneId);
        approved.Status.ShouldBe(MilestoneStatus.Approved);
        approved.ReviewedBy!.UserId.ShouldBe(owner.Id);

        // Members can't review; an approved milestone can't be submitted again
        (await member.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/review", new { approve = true })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var again = await owner.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/status", new { action = "Submit" });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe("Milestone.InvalidTransition");

        // Editing with deliverables null keeps them; deleting the milestone unlinks its tasks
        (await owner.Client.PutJsonAsync($"/api/v1/milestones/{milestoneId}", new { title = "SRS v2" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MilestonesScenario.Get(owner, milestoneId)).Deliverables.ShouldHaveSingleItem();
        (await owner.Client.DeleteAsync($"/api/v1/milestones/{milestoneId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await TasksScenario.Get(member, taskId)).MilestoneId.ShouldBeNull();
        (await owner.Client.GetAsync($"/api/v1/milestones/{milestoneId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Milestone_reminders_go_to_managers_once()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var dueId = await MilestonesScenario.Create(owner, projectId, new { title = "Demo", dueDate = today.ToString("yyyy-MM-dd") });
        await MilestonesScenario.Create(owner, projectId, new { title = "Later", dueDate = today.AddDays(30).ToString("yyyy-MM-dd") });
        await NotificationsScenario.ClearAll(owner);

        await MilestonesScenario.SendReminders(factory);
        await MilestonesScenario.SendReminders(factory);

        var reminder = (await NotificationsScenario.List(owner)).Items.ShouldHaveSingleItem();
        reminder.Type.ShouldBe(NotificationType.MilestoneDueSoon);
        reminder.MilestoneId.ShouldBe(dueId);
    }

    // ---------- Supervisors ----------

    [Fact]
    public async Task A_registered_supervisor_accepts_reads_a_private_project_and_reviews()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync("Sara", "Supervisor");
        var projectId = await _s.CreateProject(owner, visibility: "Private", type: "Graduation");
        await MessagingScenario.JoinProject(owner, projectId, member);
        await NotificationsScenario.ClearAll(owner, supervisor);

        // Members can't invite; managers can
        (await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = supervisor.Email }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email.ToUpperInvariant());

        factory.Emails.Last(supervisor.Email.ToUpperInvariant(), "supervise").Html.ShouldContain($"/supervisor-invitations/{invitationId}");
        var invited = (await NotificationsScenario.List(supervisor)).Items.ShouldHaveSingleItem();
        invited.Type.ShouldBe(NotificationType.SupervisorInvitationReceived);
        invited.InvitationId.ShouldBe(invitationId);

        // Before accepting, the private project stays hidden
        (await supervisor.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await MilestonesScenario.Mine(supervisor)).ShouldHaveSingleItem().ProjectId.ShouldBe(projectId);
        (await member.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NotificationsScenario.Types(owner)).ShouldContain(NotificationType.SupervisorJoined);

        var project = await (await supervisor.Client.GetAsync($"/api/v1/projects/{projectId}")).ReadAsync<ProjectDetailsResponse>();
        project.IsSupervisor.ShouldBeTrue();
        project.MyRole.ShouldBeNull();
        project.Supervisors.ShouldHaveSingleItem().UserId.ShouldBe(supervisor.Id);
        project.Members.Select(m => m.UserId).ShouldNotContain(supervisor.Id);

        // Reads the board and milestones, but changes no tasks
        var taskId = await TasksScenario.Create(member, projectId, new { title = "Proposal draft" });
        (await TasksScenario.Board(supervisor, projectId)).Columns[0].Tasks.ShouldHaveSingleItem().Id.ShouldBe(taskId);
        (await supervisor.Client.PostJsonAsync($"/api/v1/projects/{projectId}/tasks", new { title = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await supervisor.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/move", new { status = "Done", position = 0 })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await supervisor.Client.PostJsonAsync($"/api/v1/projects/{projectId}/milestones", new { title = "x" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Submitting notifies the supervisor, who approves and comments
        var proposal = (await MilestonesScenario.List(supervisor, projectId))[0];
        await NotificationsScenario.ClearAll(owner, supervisor);
        await MilestonesScenario.Status(owner, proposal.Id, "Submit");
        var submitted = (await NotificationsScenario.List(supervisor)).Items.ShouldHaveSingleItem();
        submitted.Type.ShouldBe(NotificationType.MilestoneSubmitted);
        submitted.MilestoneId.ShouldBe(proposal.Id);

        (await supervisor.Client.PostJsonAsync($"/api/v1/milestones/{proposal.Id}/comments", new { content = "Looks good" }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);
        (await supervisor.Client.PostJsonAsync($"/api/v1/milestones/{proposal.Id}/review", new { approve = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MilestonesScenario.Get(member, proposal.Id)).Status.ShouldBe(MilestoneStatus.Approved);
        (await NotificationsScenario.Types(owner)).ShouldContain(NotificationType.MilestoneReviewed);

        // Supervisors aren't members: no chat
        (await supervisor.Client.GetAsync($"/api/v1/projects/{projectId}/channels")).IsSuccessStatusCode.ShouldBeFalse();

        // Leaving hides the private project again
        (await supervisor.Client.DeleteAsync($"/api/v1/projects/{projectId}/supervisors/{supervisor.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await supervisor.Client.GetAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await supervisor.Client.GetAsync($"/api/v1/milestones/{proposal.Id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_unregistered_email_signs_up_then_accepts()
    {
        var owner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        var email = $"prof_{Guid.NewGuid():N}"[..15] + "@freeqy.test";

        var invitationId = await MilestonesScenario.Invite(owner, projectId, email);
        factory.Emails.Last(email, "supervise").Html.ShouldContain($"/supervisor-invitations/{invitationId}");

        // The managers see the pending invitation with its email; others don't
        var outsider = await factory.CreateUserAsync();
        (await MilestonesScenario.Supervisors(owner, projectId)).PendingInvitations.ShouldHaveSingleItem().Email.ShouldBe(email);
        (await MilestonesScenario.Supervisors(outsider, projectId)).PendingInvitations.ShouldBeEmpty();

        // Inviting the same email twice, or a member, is refused
        var twice = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email });
        twice.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await twice.ErrorCodeAsync()).ShouldBe("Project.AlreadyInvited");
        var self = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = owner.Email });
        self.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await self.ErrorCodeAsync()).ShouldBe("Project.AlreadyMember");

        // Signs up with that email, confirms it, and accepts
        var professor = await MilestonesScenario.Register(factory, email);
        (await professor.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var supervisors = await MilestonesScenario.Supervisors(owner, projectId);
        supervisors.Supervisors.ShouldHaveSingleItem();
        supervisors.PendingInvitations.ShouldBeEmpty();

        // At most two supervisors, pending invitations included
        await MilestonesScenario.Invite(owner, projectId, "second_" + email);
        var full = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email = "third_" + email });
        full.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await full.ErrorCodeAsync()).ShouldBe("Project.SupervisorsFull");

        // Managers remove supervisors
        var professorId = supervisors.Supervisors[0].UserId;
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}/supervisors/{professorId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MilestonesScenario.Supervisors(owner, projectId)).Supervisors.ShouldBeEmpty();
    }

    // ---------- Access ----------

    [Fact]
    public async Task Anonymous_callers_get_401()
    {
        var anonymous = factory.CreateClient();
        (await anonymous.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/milestones")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/milestones/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/supervisor-invitations/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync($"/api/v1/supervisor-invitations/{Guid.NewGuid()}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Outsiders_get_403_on_public_projects_and_404_on_private_ones()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var publicId = await _s.CreateProject(owner, type: "Graduation");
        var privateId = await _s.CreateProject(owner, visibility: "Private", type: "Graduation");
        var publicMilestone = (await MilestonesScenario.List(owner, publicId))[0].Id;
        var privateMilestone = (await MilestonesScenario.List(owner, privateId))[0].Id;

        var forbidden = await outsider.Client.GetAsync($"/api/v1/projects/{publicId}/milestones");
        forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await forbidden.ErrorCodeAsync()).ShouldBe("Task.NotAllowed");
        (await outsider.Client.GetAsync($"/api/v1/milestones/{publicMilestone}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.PostJsonAsync($"/api/v1/milestones/{publicMilestone}/comments", new { content = "hi" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.PostJsonAsync($"/api/v1/projects/{publicId}/supervisors/invitations", new { email = "x@freeqy.test" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Private projects never reveal themselves, their milestones or their supervisors
        var hidden = await outsider.Client.GetAsync($"/api/v1/projects/{privateId}/milestones");
        hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await hidden.ErrorCodeAsync()).ShouldBe("Project.NotFound");
        (await outsider.Client.GetAsync($"/api/v1/milestones/{privateMilestone}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.GetAsync($"/api/v1/projects/{privateId}/supervisors")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Client.PostJsonAsync($"/api/v1/projects/{privateId}/supervisors/invitations", new { email = "x@freeqy.test" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var listed = await (await outsider.Client.GetAsync("/api/v1/projects?type=Graduation&pageSize=100")).ReadAsync<PagedResponse<ProjectSummaryResponse>>();
        listed.Items.Select(p => p.Id).ShouldNotContain(privateId);

        // Unknown ids and bad input
        (await owner.Client.GetAsync($"/api/v1/milestones/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.PostAsync($"/api/v1/supervisor-invitations/{Guid.NewGuid()}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{publicId}/supervisors/invitations", new { email = "not-an-email" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.Client.PostJsonAsync($"/api/v1/projects/{publicId}/milestones", new
        {
            title = "x", deliverables = new[] { new { title = "Bad", url = "javascript:alert(1)" } }
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // A task links only to a milestone of its own project
        var taskId = await TasksScenario.Create(owner, publicId, new { title = "t" });
        var foreign = await owner.Client.PutJsonAsync($"/api/v1/tasks/{taskId}/milestone", new { milestoneId = privateMilestone });
        foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await foreign.ErrorCodeAsync()).ShouldBe("Milestone.NotInProject");
    }
}

internal static class MilestonesScenario
{
    private sealed record IdResponse(Guid Id);

    public static async Task<Guid> Create(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/milestones", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<IReadOnlyList<MilestoneResponse>> List(TestAccount user, Guid projectId) =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/milestones")).ReadAsync<List<MilestoneResponse>>();

    public static async Task<MilestoneResponse> Get(TestAccount user, Guid milestoneId) =>
        await (await user.Client.GetAsync($"/api/v1/milestones/{milestoneId}")).ReadAsync<MilestoneResponse>();

    public static async Task<PagedResponse<MilestoneCommentResponse>> Comments(TestAccount user, Guid milestoneId) =>
        await (await user.Client.GetAsync($"/api/v1/milestones/{milestoneId}/comments")).ReadAsync<PagedResponse<MilestoneCommentResponse>>();

    public static async Task Status(TestAccount user, Guid milestoneId, string action)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/status", new { action });
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public static async Task<Guid> Invite(TestAccount manager, Guid projectId, string email)
    {
        var response = await manager.Client.PostJsonAsync($"/api/v1/projects/{projectId}/supervisors/invitations", new { email });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<ProjectSupervisorsResponse> Supervisors(TestAccount user, Guid projectId) =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/supervisors")).ReadAsync<ProjectSupervisorsResponse>();

    public static async Task<List<SupervisorInvitationResponse>> Mine(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/supervisor-invitations/mine")).ReadAsync<List<SupervisorInvitationResponse>>();

    /// <summary>Signs up with <paramref name="email"/>, confirms it through the emailed link, and signs in.</summary>
    public static async Task<HttpClient> Register(FreeqyApiFactory factory, string email)
    {
        var anonymous = factory.CreateClient();
        var userName = "prof_" + Guid.NewGuid().ToString("N")[..10];
        (await anonymous.PostAsJsonAsync("/api/v1/auth/register",
            new { email, userName, password = TestAccounts.Password, firstName = "Prof", lastName = "Essor", acceptTerms = true })).EnsureSuccessStatusCode();

        var (userId, code) = factory.Emails.Last(email, "confirm").ReadLink();
        (await anonymous.PostAsJsonAsync("/api/v1/auth/confirm-email", new { userId, code })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        return await factory.SignInAsync(email, TestAccounts.Password);
    }

    public static async Task SendReminders(FreeqyApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ISender>().Send(new SendMilestoneRemindersCommand())).IsSuccess.ShouldBeTrue();
    }
}
