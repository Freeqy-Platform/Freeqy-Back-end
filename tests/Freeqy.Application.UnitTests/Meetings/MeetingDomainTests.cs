using Freeqy.Domain.Meetings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.UnitTests.Meetings;

public class MeetingDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _owner = Guid.NewGuid();

    private static MeetingDetails Details(DateTime? startsAt = null, int duration = 60) =>
        new("  Sprint review ", " Demo ", startsAt ?? Now.AddDays(1), duration, MeetingLocationType.Online, "https://meet.test/abc", null);

    private Project NewProject() =>
        Project.CreateForUser(new ProjectDetails("Smart Campus", null, ProjectVisibility.Public, Guid.NewGuid(), []), _owner, Now);

    private Guid AddMember(Project project, ProjectRole role = ProjectRole.Member)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(project.ActorFor(_owner, null), member, role, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private Meeting Schedule(Project project, IReadOnlyCollection<Guid>? attendees = null, Guid? organizer = null) =>
        Meeting.ScheduleForProject(project.Id, MeetingScope.ForProject(project, null), organizer ?? _owner, Details(), attendees, Now).Value;

    // ---------- Scope ----------

    [Fact]
    public void Project_scope_includes_owning_team_managers_as_managers()
    {
        var teamOwner = Guid.NewGuid();
        var team = Team.Create("Team", null, TeamVisibility.Public, teamOwner, Now);
        var teamMember = Guid.NewGuid();
        team.Accept(team.Invite(teamOwner, teamMember, TeamRole.Member, Now).Value.Id, teamMember, Now).IsSuccess.ShouldBeTrue();
        var project = Project.CreateForTeam(
            new ProjectDetails("Team project", null, ProjectVisibility.Private, Guid.NewGuid(), []), team, teamOwner, Now).Value;

        var scope = MeetingScope.ForProject(project, team);

        scope.IsMember(teamOwner).ShouldBeTrue();
        scope.CanManage(teamOwner).ShouldBeTrue();
        // Plain team members aren't project members
        scope.IsMember(teamMember).ShouldBeFalse();
    }

    [Fact]
    public void Team_scope_managers_are_owner_and_admins()
    {
        var owner = Guid.NewGuid();
        var team = Team.Create("Team", null, TeamVisibility.Public, owner, Now);
        var admin = Guid.NewGuid();
        var member = Guid.NewGuid();
        team.Accept(team.Invite(owner, admin, TeamRole.Admin, Now).Value.Id, admin, Now);
        team.Accept(team.Invite(owner, member, TeamRole.Member, Now).Value.Id, member, Now);

        var scope = MeetingScope.ForTeam(team);

        scope.Members.Count.ShouldBe(3);
        scope.Managers.ShouldBe([owner, admin], ignoreOrder: true);
    }

    // ---------- Schedule ----------

    [Fact]
    public void Scheduling_invites_every_member_by_default_and_the_organizer_accepts()
    {
        var project = NewProject();
        var member = AddMember(project);

        var meeting = Schedule(project);

        meeting.Title.ShouldBe("Sprint review");
        meeting.Description.ShouldBe("Demo");
        meeting.EndsAt.ShouldBe(meeting.StartsAt.AddMinutes(60));
        meeting.Status.ShouldBe(MeetingStatus.Scheduled);
        meeting.AttendeeOf(_owner)!.Response.ShouldBe(RsvpStatus.Accepted);
        meeting.AttendeeOf(member)!.Response.ShouldBe(RsvpStatus.Pending);
        var scheduled = meeting.DomainEvents.OfType<MeetingScheduled>().ShouldHaveSingleItem();
        scheduled.AttendeeIds.ShouldBe([_owner, member], ignoreOrder: true);
    }

    [Fact]
    public void Chosen_attendees_must_be_members_and_the_organizer_always_attends()
    {
        var project = NewProject();
        var member = AddMember(project);
        AddMember(project);
        var scope = MeetingScope.ForProject(project, null);

        var meeting = Meeting.ScheduleForProject(project.Id, scope, _owner, Details(), [member], Now).Value;
        meeting.Attendees.Select(a => a.UserId).ShouldBe([member, _owner], ignoreOrder: true);

        Meeting.ScheduleForProject(project.Id, scope, _owner, Details(), [Guid.NewGuid()], Now)
            .Error.ShouldBe(MeetingErrors.AttendeeNotMember);
    }

    [Fact]
    public void Only_managers_schedule_and_only_in_the_future()
    {
        var project = NewProject();
        var member = AddMember(project);
        var lead = AddMember(project, ProjectRole.Lead);
        var scope = MeetingScope.ForProject(project, null);

        Meeting.ScheduleForProject(project.Id, scope, member, Details(), null, Now).Error.ShouldBe(MeetingErrors.NotAllowed);
        Meeting.ScheduleForProject(project.Id, scope, Guid.NewGuid(), Details(), null, Now).Error.ShouldBe(MeetingErrors.NotAllowed);
        Meeting.ScheduleForProject(project.Id, scope, lead, Details(Now), null, Now).Error.ShouldBe(MeetingErrors.StartsInPast);
        Meeting.ScheduleForProject(project.Id, scope, lead, Details(), null, Now).IsSuccess.ShouldBeTrue();
    }

    // ---------- Update ----------

    [Fact]
    public void Moving_the_meeting_resets_answers_and_reports_added_attendees()
    {
        var project = NewProject();
        var first = AddMember(project);
        var second = AddMember(project);
        var meeting = Schedule(project, [first]);
        meeting.Respond(first, RsvpStatus.Accepted, Now).IsSuccess.ShouldBeTrue();
        meeting.ClearDomainEvents();

        var scope = MeetingScope.ForProject(project, null);
        meeting.Update(scope, _owner, Details(Now.AddDays(2)), [first, second], Now).IsSuccess.ShouldBeTrue();

        meeting.AttendeeOf(first)!.Response.ShouldBe(RsvpStatus.Pending);
        meeting.AttendeeOf(_owner)!.Response.ShouldBe(RsvpStatus.Accepted);
        var updated = meeting.DomainEvents.OfType<MeetingUpdated>().ShouldHaveSingleItem();
        updated.TimeChanged.ShouldBeTrue();
        updated.AttendeeIds.ShouldBe([first, _owner], ignoreOrder: true);
        updated.AddedAttendeeIds.ShouldBe([second]);
    }

    [Fact]
    public void Editing_without_moving_keeps_answers_and_null_attendees_keeps_the_list()
    {
        var project = NewProject();
        var member = AddMember(project);
        var meeting = Schedule(project);
        meeting.Respond(member, RsvpStatus.Tentative, Now);

        meeting.Update(MeetingScope.ForProject(project, null), _owner, Details() with { Title = "Renamed" }, null, Now).IsSuccess.ShouldBeTrue();

        meeting.Title.ShouldBe("Renamed");
        meeting.AttendeeOf(member)!.Response.ShouldBe(RsvpStatus.Tentative);
        meeting.DomainEvents.OfType<MeetingUpdated>().Single().TimeChanged.ShouldBeFalse();
    }

    [Fact]
    public void Organizer_or_manager_edits_but_not_plain_members()
    {
        var project = NewProject();
        var lead = AddMember(project, ProjectRole.Lead);
        var member = AddMember(project);
        var meeting = Schedule(project, organizer: lead);
        var scope = MeetingScope.ForProject(project, null);

        meeting.CanEdit(scope, lead).ShouldBeTrue();
        meeting.CanEdit(scope, _owner).ShouldBeTrue();
        meeting.Update(scope, member, Details(), null, Now).Error.ShouldBe(MeetingErrors.NotAllowed);
    }

    // ---------- Cancel / respond ----------

    [Fact]
    public void Cancelled_and_started_meetings_are_read_only()
    {
        var project = NewProject();
        var member = AddMember(project);
        var scope = MeetingScope.ForProject(project, null);
        var meeting = Schedule(project);

        meeting.Cancel(scope, _owner, Now).IsSuccess.ShouldBeTrue();
        meeting.Status.ShouldBe(MeetingStatus.Cancelled);
        meeting.DomainEvents.OfType<MeetingCancelled>().Single().AttendeeIds.Count.ShouldBe(2);
        meeting.Cancel(scope, _owner, Now).Error.ShouldBe(MeetingErrors.Cancelled);
        meeting.Respond(member, RsvpStatus.Accepted, Now).Error.ShouldBe(MeetingErrors.Cancelled);

        var started = Schedule(project);
        started.Update(scope, _owner, Details(), null, started.StartsAt).Error.ShouldBe(MeetingErrors.AlreadyStarted);
    }

    [Fact]
    public void Only_attendees_answer_and_pending_is_not_an_answer()
    {
        var project = NewProject();
        var invited = AddMember(project);
        var notInvited = AddMember(project);
        var meeting = Schedule(project, [invited]);

        meeting.Respond(notInvited, RsvpStatus.Accepted, Now).Error.ShouldBe(MeetingErrors.NotAttendee);
        meeting.Respond(invited, RsvpStatus.Pending, Now).Error.ShouldBe(MeetingErrors.InvalidResponse);
        meeting.Respond(invited, RsvpStatus.Declined, Now).IsSuccess.ShouldBeTrue();
        meeting.AttendeeOf(invited)!.RespondedAt.ShouldBe(Now);
    }

    // ---------- Membership and reminders ----------

    [Fact]
    public void Former_members_leave_upcoming_meetings_and_deletion_cancels_without_notice()
    {
        var project = NewProject();
        var member = AddMember(project);
        var meeting = Schedule(project);
        meeting.ClearDomainEvents();

        project.Leave(member).IsSuccess.ShouldBeTrue();
        meeting.RemoveAttendeesOutside(MeetingScope.ForProject(project, null), Now).ShouldBe(1);
        meeting.AttendeeOf(member).ShouldBeNull();

        meeting.CancelWithoutNotice(Now).ShouldBeTrue();
        meeting.Status.ShouldBe(MeetingStatus.Cancelled);
        meeting.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Reminder_is_sent_once_within_the_lead_time_to_attendees_who_did_not_decline()
    {
        var project = NewProject();
        var declined = AddMember(project);
        var meeting = Schedule(project);
        meeting.Respond(declined, RsvpStatus.Declined, Now);
        var lead = TimeSpan.FromMinutes(15);

        meeting.SendReminderIfDue(Now, lead).ShouldBeFalse(); // starts tomorrow

        var shortlyBefore = meeting.StartsAt.AddMinutes(-10);
        meeting.SendReminderIfDue(shortlyBefore, lead).ShouldBeTrue();
        meeting.SendReminderIfDue(shortlyBefore.AddMinutes(1), lead).ShouldBeFalse();
        meeting.DomainEvents.OfType<MeetingReminderDue>().Single().AttendeeIds.ShouldBe([_owner]);
    }

    [Fact]
    public void Moving_the_meeting_rearms_the_reminder()
    {
        var project = NewProject();
        var meeting = Schedule(project);
        var lead = TimeSpan.FromMinutes(15);
        var shortlyBefore = meeting.StartsAt.AddMinutes(-10);
        meeting.SendReminderIfDue(shortlyBefore, lead).ShouldBeTrue();

        meeting.Update(MeetingScope.ForProject(project, null), _owner, Details(meeting.StartsAt.AddHours(2)), null, shortlyBefore)
            .IsSuccess.ShouldBeTrue();

        meeting.ReminderSentAt.ShouldBeNull();
        meeting.SendReminderIfDue(meeting.StartsAt.AddMinutes(-5), lead).ShouldBeTrue();
    }
}
