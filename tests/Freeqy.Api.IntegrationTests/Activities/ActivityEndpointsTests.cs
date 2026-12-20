using System.Net;
using System.Text.Json.Serialization;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Kanban;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Milestones;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Activities;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Activities;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Activities;

[Collection(ApiCollection.Name)]
public sealed class ActivityEndpointsTests(FreeqyApiFactory factory)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly MessagingScenario _s = new(factory);

    // ---------- Happy paths ----------

    [Fact]
    public async Task The_project_log_records_what_happens_newest_first()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);

        // Tasks: created, moved twice in a row (one entry), completed, reordered (not logged), deleted
        var taskId = await TasksScenario.Create(member, projectId, new { title = "Login page" });
        await ActivityScenario.Move(member, taskId, "InProgress");
        await ActivityScenario.Move(member, taskId, "Review");
        await ActivityScenario.Move(member, taskId, "Done");
        await ActivityScenario.Move(member, taskId, "Done");
        (await member.Client.DeleteAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Members, milestones, resources, meetings and the project itself
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/members/{member.Id}/role", new { role = "Lead" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var milestoneId = await MilestonesScenario.Create(owner, projectId, new { title = "SRS" });
        await MilestonesScenario.Status(owner, milestoneId, "Start");
        await MilestonesScenario.Status(owner, milestoneId, "Submit");
        (await owner.Client.PostJsonAsync($"/api/v1/milestones/{milestoneId}/review", new { approve = true })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var resourceId = await ActivityScenario.AddLink(member, projectId, "Repo");
        (await member.Client.DeleteAsync($"/api/v1/resources/{resourceId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var meetingId = await ActivityScenario.ScheduleMeeting(owner, projectId, "Sprint review");
        (await owner.Client.PostAsync($"/api/v1/meetings/{meetingId}/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Active" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.PutJsonAsync($"/api/v1/projects/{projectId}/status", new { status = "Active" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}/members/{member.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var log = await ActivityScenario.ForProject(owner, projectId, "pageSize=100");
        log.Items.Select(e => e.Type).ShouldBe([
            ActivityType.MemberRemoved,
            ActivityType.ProjectStatusChanged,
            ActivityType.MeetingCancelled,
            ActivityType.MeetingScheduled,
            ActivityType.ResourceDeleted,
            ActivityType.ResourceAdded,
            ActivityType.MilestoneApproved,
            ActivityType.MilestoneSubmitted,
            ActivityType.MilestoneStarted,
            ActivityType.MilestoneCreated,
            ActivityType.MemberRoleChanged,
            ActivityType.TaskDeleted,
            ActivityType.TaskCompleted,
            ActivityType.TaskMoved,
            ActivityType.TaskCreated,
            ActivityType.MemberJoined,
            ActivityType.ProjectCreated
        ]);
        log.TotalCount.ShouldBe(17);
        log.Items.ShouldAllBe(e => e.ProjectId == projectId && e.ProjectName.Length > 0);

        var moved = log.Items.Single(e => e.Type == ActivityType.TaskMoved);
        moved.Count.ShouldBe(2);
        moved.Detail.ShouldBe("Review");
        moved.TaskId.ShouldBe(taskId);
        moved.Title.ShouldBe("Login page");
        moved.Actor!.UserId.ShouldBe(member.Id);
        log.Items.Single(e => e.Type == ActivityType.TaskDeleted).Title.ShouldBe("Login page");

        var removed = log.Items[0];
        removed.Actor!.UserId.ShouldBe(owner.Id);
        removed.TargetUser!.UserId.ShouldBe(member.Id);
        log.Items.Single(e => e.Type == ActivityType.MemberRoleChanged).Detail.ShouldBe("Lead");
        log.Items.Single(e => e.Type == ActivityType.ProjectStatusChanged).Detail.ShouldBe("Active");
        log.Items.Single(e => e.Type == ActivityType.MilestoneApproved).MilestoneId.ShouldBe(milestoneId);
        var resource = log.Items.Single(e => e.Type == ActivityType.ResourceDeleted);
        (resource.ResourceId, resource.Title, resource.Detail).ShouldBe((resourceId, "Repo", "Link"));
        log.Items.Single(e => e.Type == ActivityType.MeetingScheduled).MeetingId.ShouldBe(meetingId);
        log.Items.Single(e => e.Type == ActivityType.MemberJoined).Actor!.UserId.ShouldBe(member.Id);
        log.Items.ShouldAllBe(e => e.OccurredAt.Kind == DateTimeKind.Utc);

        // Filters and paging
        var tasks = await ActivityScenario.ForProject(owner, projectId, "category=Tasks");
        tasks.Items.Select(e => e.Type).ShouldBe([ActivityType.TaskDeleted, ActivityType.TaskCompleted, ActivityType.TaskMoved, ActivityType.TaskCreated]);
        var byMember = await ActivityScenario.ForProject(owner, projectId, $"actorId={member.Id}&category=Resources");
        byMember.Items.Count.ShouldBe(2);
        var page = await ActivityScenario.ForProject(owner, projectId, "page=2&pageSize=5");
        page.Items.Count.ShouldBe(5);
        page.Items[0].Type.ShouldBe(ActivityType.ResourceAdded);
        page.HasNextPage.ShouldBeTrue();
        (await owner.Client.GetAsync($"/api/v1/projects/{projectId}/activity?pageSize=0")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await owner.Client.GetAsync($"/api/v1/projects/{projectId}/activity?category=Nope")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_feed_merges_my_projects_and_hides_others_and_deleted_ones()
    {
        var me = await factory.CreateUserAsync();
        var stranger = await factory.CreateUserAsync();
        var mineId = await _s.CreateProject(me, visibility: "Private");
        var joinedId = await _s.CreateProject(stranger);
        await MessagingScenario.JoinProject(stranger, joinedId, me);
        var otherPrivateId = await _s.CreateProject(stranger, visibility: "Private");
        var otherPublicId = await _s.CreateProject(stranger);
        await TasksScenario.Create(stranger, otherPrivateId, new { title = "Secret roadmap" });
        await TasksScenario.Create(stranger, otherPublicId, new { title = "Public but not mine" });
        await TasksScenario.Create(stranger, joinedId, new { title = "Shared work" });

        var feed = await ActivityScenario.Mine(me, "pageSize=100");
        feed.Items.Select(e => e.ProjectId).Distinct().ShouldBe([joinedId, mineId], ignoreOrder: true);
        feed.Items.ShouldNotContain(e => e.Title == "Secret roadmap" || e.Title == "Public but not mine");
        feed.Items[0].Title.ShouldBe("Shared work");
        feed.Items[0].Actor!.UserId.ShouldBe(stranger.Id);

        (await ActivityScenario.Mine(me, $"projectId={joinedId}&category=Tasks")).Items.ShouldHaveSingleItem().Title.ShouldBe("Shared work");
        (await ActivityScenario.Mine(me, $"projectId={otherPrivateId}")).Items.ShouldBeEmpty();

        // Deleting a project hides its entries everywhere
        (await me.Client.DeleteAsync($"/api/v1/projects/{mineId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ActivityScenario.Mine(me, "pageSize=100")).Items.ShouldAllBe(e => e.ProjectId == joinedId);
        (await me.Client.GetAsync($"/api/v1/projects/{mineId}/activity")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_supervisor_reads_the_log_of_a_private_project_and_sees_it_in_the_feed()
    {
        var owner = await factory.CreateUserAsync();
        var supervisor = await factory.CreateUserAsync("Sara", "Supervisor");
        var projectId = await _s.CreateProject(owner, visibility: "Private", type: "Graduation");
        var invitationId = await MilestonesScenario.Invite(owner, projectId, supervisor.Email);
        (await supervisor.Client.PostAsync($"/api/v1/supervisor-invitations/{invitationId}/accept", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var log = await ActivityScenario.ForProject(supervisor, projectId);
        log.Items[0].Type.ShouldBe(ActivityType.SupervisorJoined);
        log.Items[0].Actor!.UserId.ShouldBe(supervisor.Id);
        // The Graduation template isn't logged
        log.Items.ShouldNotContain(e => e.Type == ActivityType.MilestoneCreated);
        (await ActivityScenario.Mine(supervisor)).Items.ShouldContain(e => e.ProjectId == projectId);

        // Leaving is logged, and the log closes to them
        (await supervisor.Client.DeleteAsync($"/api/v1/projects/{projectId}/supervisors/{supervisor.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ActivityScenario.ForProject(owner, projectId)).Items[0].Type.ShouldBe(ActivityType.SupervisorLeft);
        (await supervisor.Client.GetAsync($"/api/v1/projects/{projectId}/activity")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ActivityScenario.Mine(supervisor)).Items.ShouldNotContain(e => e.ProjectId == projectId);
    }

    [Fact]
    public async Task Members_watching_the_board_get_activity_events()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);

        await using var hub = await ConnectAsync(member);
        var received = new List<ActivityEntryResponse>();
        var created = new TaskCompletionSource<ActivityEntryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mergedTwice = new TaskCompletionSource<ActivityEntryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<ActivityEntryResponse>("ActivityAdded", entry =>
        {
            lock (received)
                received.Add(entry);
            if (entry.Type == ActivityType.TaskCreated)
                created.TrySetResult(entry);
            if (entry is { Type: ActivityType.TaskMoved, Count: 2 })
                mergedTwice.TrySetResult(entry);
        });
        await hub.InvokeAsync("JoinBoard", projectId);

        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Live" });
        var entry = await created.Task.WaitAsync(Timeout);
        entry.TaskId.ShouldBe(taskId);
        entry.Actor!.UserId.ShouldBe(owner.Id);

        await ActivityScenario.Move(owner, taskId, "InProgress");
        await ActivityScenario.Move(owner, taskId, "Review");
        var merged = await mergedTwice.Task.WaitAsync(Timeout);
        merged.Detail.ShouldBe("Review");
        lock (received)
            received.Where(e => e.Type == ActivityType.TaskMoved).Select(e => e.Id).Distinct().ShouldHaveSingleItem().ShouldBe(merged.Id);
    }

    // ---------- Access ----------

    [Fact]
    public async Task Outsiders_get_403_for_a_public_project_and_404_for_a_private_one()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var publicId = await _s.CreateProject(owner);
        var privateId = await _s.CreateProject(owner, visibility: "Private");
        await TasksScenario.Create(owner, privateId, new { title = "Hidden plan" });

        var forbidden = await outsider.Client.GetAsync($"/api/v1/projects/{publicId}/activity");
        forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await forbidden.ErrorCodeAsync()).ShouldBe("Task.NotAllowed");

        var hidden = await outsider.Client.GetAsync($"/api/v1/projects/{privateId}/activity");
        hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await hidden.ErrorCodeAsync()).ShouldBe("Project.NotFound");
        (await outsider.Client.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/activity")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Nothing of either project leaks into the outsider's feed, even when filtered by id
        (await ActivityScenario.Mine(outsider, $"projectId={privateId}")).Items.ShouldBeEmpty();
        (await ActivityScenario.Mine(outsider, "pageSize=100")).Items.ShouldNotContain(e => e.ProjectId == publicId || e.ProjectId == privateId);
    }

    [Fact]
    public async Task A_removed_member_loses_the_log_of_a_private_project()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner, visibility: "Private");
        await MessagingScenario.JoinProject(owner, projectId, member);
        (await member.Client.GetAsync($"/api/v1/projects/{projectId}/activity")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await member.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await member.Client.GetAsync($"/api/v1/projects/{projectId}/activity")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ActivityScenario.Mine(member, "pageSize=100")).Items.ShouldNotContain(e => e.ProjectId == projectId);
        (await ActivityScenario.ForProject(owner, projectId)).Items[0].Type.ShouldBe(ActivityType.MemberLeft);
    }

    [Fact]
    public async Task Activity_routes_need_a_signed_in_user()
    {
        var anonymous = factory.CreateClient();
        (await anonymous.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/activity")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/activity/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<HubConnection> ConnectAsync(TestAccount user)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "hubs/board"), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(user.Client.DefaultRequestHeaders.Authorization!.Parameter);
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        await connection.StartAsync();
        return connection;
    }
}

internal static class ActivityScenario
{
    private sealed record IdResponse(Guid Id);

    public static async Task<PagedResponse<ActivityEntryResponse>> ForProject(TestAccount user, Guid projectId, string query = "")
    {
        var response = await user.Client.GetAsync($"/api/v1/projects/{projectId}/activity?{query}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<PagedResponse<ActivityEntryResponse>>();
    }

    public static async Task<PagedResponse<ActivityEntryResponse>> Mine(TestAccount user, string query = "")
    {
        var response = await user.Client.GetAsync($"/api/v1/activity/mine?{query}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<PagedResponse<ActivityEntryResponse>>();
    }

    public static async Task Move(TestAccount user, Guid taskId, string status)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/move", new { status, position = 0 });
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public static async Task<Guid> AddLink(TestAccount user, Guid projectId, string title)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/resources/links", new { title, url = "https://github.com/freeqy/app" });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> ScheduleMeeting(TestAccount user, Guid projectId, string title)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", new
        {
            title,
            startsAt = DateTimeOffset.UtcNow.AddDays(1),
            durationMinutes = 30,
            locationType = "Online",
            link = "https://meet.test/abc"
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }
}
