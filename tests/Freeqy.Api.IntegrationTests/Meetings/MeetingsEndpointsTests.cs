using System.Net;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Api.IntegrationTests.Notifications;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Meetings;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Notifications;
using Freeqy.Infrastructure.Persistence;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Meetings;

[Collection(ApiCollection.Name)]
public sealed class MeetingsEndpointsTests(FreeqyApiFactory factory)
{
    private readonly MessagingScenario _s = new(factory);

    private static object Body(DateTimeOffset? startsAt = null, Guid[]? attendeeIds = null, string title = "Sprint review") => new
    {
        title,
        description = "Demo of the sprint",
        startsAt = startsAt ?? DateTimeOffset.UtcNow.AddDays(1),
        durationMinutes = 45,
        locationType = "Online",
        link = "https://meet.test/abc",
        attendeeIds
    };

    // ---------- Happy paths ----------

    [Fact]
    public async Task Lead_schedules_a_project_meeting_and_members_are_notified()
    {
        var owner = await factory.CreateUserAsync();
        var lead = await factory.CreateUserAsync("Lina", "Lead");
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, lead, "Lead");
        await MessagingScenario.JoinProject(owner, projectId, member);
        await NotificationsScenario.ClearAll(owner, lead, member);

        // 18:00 in Cairo is stored as 16:00 UTC
        var day = DateTime.UtcNow.Date.AddDays(3);
        var startsAt = new DateTimeOffset(day.Year, day.Month, day.Day, 18, 0, 0, TimeSpan.FromHours(2));
        var response = await lead.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", Body(startsAt));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var meetingId = (await response.ReadAsync<IdResponse>()).Id;

        var meeting = await MeetingsScenario.Get(member, meetingId);
        meeting.ProjectId.ShouldBe(projectId);
        meeting.StartsAt.ShouldBe(startsAt.UtcDateTime);
        meeting.StartsAt.Kind.ShouldBe(DateTimeKind.Utc);
        meeting.EndsAt.ShouldBe(startsAt.UtcDateTime.AddMinutes(45));
        meeting.Organizer.UserId.ShouldBe(lead.Id);
        meeting.Attendees.Select(a => a.UserId).ShouldBe([owner.Id, lead.Id, member.Id], ignoreOrder: true);
        meeting.MyResponse.ShouldBe(RsvpStatus.Pending);
        meeting.CanEdit.ShouldBeFalse();

        var notification = (await NotificationsScenario.List(member)).Items.ShouldHaveSingleItem();
        notification.Type.ShouldBe(NotificationType.MeetingScheduled);
        notification.MeetingId.ShouldBe(meetingId);
        notification.ProjectId.ShouldBe(projectId);
        notification.Actor!.UserId.ShouldBe(lead.Id);
        notification.Body.ShouldStartWith("Lina Lead invited you to \"Sprint review\"");
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.MeetingScheduled]);
        (await NotificationsScenario.Types(lead)).ShouldBeEmpty();

        var list = await MeetingsScenario.ProjectMeetings(member, projectId);
        list.Items.ShouldHaveSingleItem().AttendeeCount.ShouldBe(3);
        (await MeetingsScenario.Mine(member)).Items.Select(m => m.Id).ShouldContain(meetingId);
    }

    [Fact]
    public async Task Team_admin_schedules_for_chosen_attendees_who_answer()
    {
        var owner = await factory.CreateUserAsync();
        var admin = await factory.CreateUserAsync();
        var invited = await factory.CreateUserAsync();
        var other = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, admin, "Admin");
        await MessagingScenario.JoinTeam(owner, teamId, invited, "Member");
        await MessagingScenario.JoinTeam(owner, teamId, other, "Member");
        await NotificationsScenario.ClearAll(owner, admin, invited, other);

        var meetingId = await MeetingsScenario.ScheduleForTeam(admin, teamId, Body(attendeeIds: [invited.Id]));

        (await NotificationsScenario.Types(invited)).ShouldBe([NotificationType.MeetingScheduled]);
        (await NotificationsScenario.Types(other)).ShouldBeEmpty();

        (await invited.Client.PutJsonAsync($"/api/v1/meetings/{meetingId}/response", new { response = "Accepted" }))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        // Members who aren't invited still see the meeting but can't answer
        (await MeetingsScenario.Get(other, meetingId)).MyResponse.ShouldBeNull();
        var notInvited = await other.Client.PutJsonAsync($"/api/v1/meetings/{meetingId}/response", new { response = "Accepted" });
        notInvited.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await notInvited.ErrorCodeAsync()).ShouldBe("Meeting.NotAttendee");

        var meeting = await MeetingsScenario.Get(owner, meetingId);
        meeting.TeamId.ShouldBe(teamId);
        meeting.CanEdit.ShouldBeTrue();
        meeting.Attendees.Single(a => a.UserId == invited.Id).Response.ShouldBe(RsvpStatus.Accepted);
        (await MeetingsScenario.TeamMeetings(other, teamId)).Items.ShouldHaveSingleItem().Id.ShouldBe(meetingId);
    }

    [Fact]
    public async Task Moving_a_meeting_resets_answers_and_notifies_old_and_new_attendees()
    {
        var owner = await factory.CreateUserAsync();
        var first = await factory.CreateUserAsync();
        var second = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, first);
        await MessagingScenario.JoinProject(owner, projectId, second);
        var meetingId = await MeetingsScenario.ScheduleForProject(owner, projectId, Body(attendeeIds: [first.Id]));
        (await first.Client.PutJsonAsync($"/api/v1/meetings/{meetingId}/response", new { response = "Accepted" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await NotificationsScenario.ClearAll(owner, first, second);

        var update = await owner.Client.PutJsonAsync($"/api/v1/meetings/{meetingId}",
            Body(DateTimeOffset.UtcNow.AddDays(2), [first.Id, second.Id], "Sprint review (moved)"));
        update.StatusCode.ShouldBe(HttpStatusCode.NoContent, await update.Content.ReadAsStringAsync());

        var meeting = await MeetingsScenario.Get(first, meetingId);
        meeting.Title.ShouldBe("Sprint review (moved)");
        meeting.MyResponse.ShouldBe(RsvpStatus.Pending);
        (await NotificationsScenario.Types(first)).ShouldBe([NotificationType.MeetingUpdated]);
        (await NotificationsScenario.List(first)).Items[0].Body.ShouldContain("Please answer again");
        (await NotificationsScenario.Types(second)).ShouldBe([NotificationType.MeetingScheduled]);
    }

    [Fact]
    public async Task Cancelling_keeps_the_meeting_read_only_and_notifies_attendees()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var meetingId = await MeetingsScenario.ScheduleForProject(owner, projectId, Body());
        await NotificationsScenario.ClearAll(member);

        (await owner.Client.PostAsync($"/api/v1/meetings/{meetingId}/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await MeetingsScenario.Get(member, meetingId)).Status.ShouldBe(MeetingStatus.Cancelled);
        (await NotificationsScenario.Types(member)).ShouldBe([NotificationType.MeetingCancelled]);
        (await MeetingsScenario.ProjectMeetings(member, projectId)).Items.ShouldBeEmpty();
        (await MeetingsScenario.ProjectMeetings(member, projectId, "includeCancelled=true")).Items.ShouldHaveSingleItem();

        var again = await owner.Client.PutJsonAsync($"/api/v1/meetings/{meetingId}", Body());
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ErrorCodeAsync()).ShouldBe("Meeting.Cancelled");
    }

    [Fact]
    public async Task Reminder_goes_out_once_shortly_before_the_start()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var decliner = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        await MessagingScenario.JoinProject(owner, projectId, decliner);
        var meetingId = await MeetingsScenario.ScheduleForProject(owner, projectId, Body(DateTimeOffset.UtcNow.AddMinutes(10)));
        (await decliner.Client.PutJsonAsync($"/api/v1/meetings/{meetingId}/response", new { response = "Declined" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await NotificationsScenario.ClearAll(owner, member, decliner);

        await MeetingsScenario.SendReminders(factory);
        await MeetingsScenario.SendReminders(factory);

        var reminder = (await NotificationsScenario.List(member)).Items.ShouldHaveSingleItem();
        reminder.Type.ShouldBe(NotificationType.MeetingReminder);
        reminder.MeetingId.ShouldBe(meetingId);
        reminder.Actor.ShouldBeNull();
        (await NotificationsScenario.Types(owner)).ShouldBe([NotificationType.MeetingReminder]);
        (await NotificationsScenario.Types(decliner)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Leaving_the_project_removes_the_attendee_and_deleting_it_cancels_its_meetings()
    {
        var owner = await factory.CreateUserAsync();
        var leaver = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, leaver);
        var meetingId = await MeetingsScenario.ScheduleForProject(owner, projectId, Body());

        (await leaver.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MeetingsScenario.Get(owner, meetingId)).Attendees.Select(a => a.UserId).ShouldBe([owner.Id]);
        (await MeetingsScenario.Mine(leaver)).Items.ShouldNotContain(m => m.Id == meetingId);

        await NotificationsScenario.ClearAll(owner);
        (await owner.Client.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.Meetings.SingleAsync(m => m.Id == meetingId)).Status.ShouldBe(MeetingStatus.Cancelled);
        // The owner acted, and the cancellation itself is silent
        (await NotificationsScenario.Types(owner)).ShouldBeEmpty();
    }

    // ---------- Errors ----------

    [Fact]
    public async Task Anonymous_callers_get_401()
    {
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync($"/api/v1/meetings/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/v1/meetings/mine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostJsonAsync($"/api/v1/projects/{Guid.NewGuid()}/meetings", Body())).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Plain_members_and_public_outsiders_get_403()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);
        var meetingId = await MeetingsScenario.ScheduleForProject(owner, projectId, Body());

        var memberSchedules = await member.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", Body());
        memberSchedules.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await memberSchedules.ErrorCodeAsync()).ShouldBe("Meeting.NotAllowed");
        (await member.Client.PostAsync($"/api/v1/meetings/{meetingId}/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/meetings")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.Client.GetAsync($"/api/v1/meetings/{meetingId}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Private_projects_unknown_ids_and_bad_input()
    {
        var owner = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var stranger = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner, visibility: "Private");
        var meetingId = await MeetingsScenario.ScheduleForProject(owner, projectId, Body());

        // Private projects never reveal themselves or their meetings
        var list = await outsider.Client.GetAsync($"/api/v1/projects/{projectId}/meetings");
        list.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await list.ErrorCodeAsync()).ShouldBe("Project.NotFound");
        var get = await outsider.Client.GetAsync($"/api/v1/meetings/{meetingId}");
        get.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await get.ErrorCodeAsync()).ShouldBe("Meeting.NotFound");
        (await outsider.Client.PostAsync($"/api/v1/meetings/{meetingId}/cancel", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await owner.Client.GetAsync($"/api/v1/meetings/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.Client.GetAsync($"/api/v1/teams/{Guid.NewGuid()}/meetings")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var past = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", Body(DateTimeOffset.UtcNow.AddHours(-1)));
        past.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await past.ErrorCodeAsync()).ShouldBe("Meeting.StartsInPast");

        var notMember = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", Body(attendeeIds: [stranger.Id]));
        notMember.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await notMember.ErrorCodeAsync()).ShouldBe("Meeting.AttendeeNotMember");

        var noLink = await owner.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings",
            new { title = "x", startsAt = DateTimeOffset.UtcNow.AddDays(1), durationMinutes = 5, locationType = "Online" });
        noLink.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noLink.ErrorCodeAsync()).ShouldBe("Validation.Failed");
    }

    private sealed record IdResponse(Guid Id);
}

internal static class MeetingsScenario
{
    private sealed record IdResponse(Guid Id);

    public static async Task<Guid> ScheduleForProject(TestAccount user, Guid projectId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/projects/{projectId}/meetings", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<Guid> ScheduleForTeam(TestAccount user, Guid teamId, object body)
    {
        var response = await user.Client.PostJsonAsync($"/api/v1/teams/{teamId}/meetings", body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.ReadAsync<IdResponse>()).Id;
    }

    public static async Task<MeetingDetailsResponse> Get(TestAccount user, Guid meetingId) =>
        await (await user.Client.GetAsync($"/api/v1/meetings/{meetingId}")).ReadAsync<MeetingDetailsResponse>();

    public static async Task<PagedResponse<MeetingSummaryResponse>> ProjectMeetings(TestAccount user, Guid projectId, string query = "") =>
        await (await user.Client.GetAsync($"/api/v1/projects/{projectId}/meetings?{query}")).ReadAsync<PagedResponse<MeetingSummaryResponse>>();

    public static async Task<PagedResponse<MeetingSummaryResponse>> TeamMeetings(TestAccount user, Guid teamId) =>
        await (await user.Client.GetAsync($"/api/v1/teams/{teamId}/meetings")).ReadAsync<PagedResponse<MeetingSummaryResponse>>();

    public static async Task<PagedResponse<MeetingSummaryResponse>> Mine(TestAccount user) =>
        await (await user.Client.GetAsync("/api/v1/meetings/mine?pageSize=100")).ReadAsync<PagedResponse<MeetingSummaryResponse>>();

    public static async Task SendReminders(FreeqyApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ISender>().Send(new SendMeetingRemindersCommand())).IsSuccess.ShouldBeTrue();
    }
}
