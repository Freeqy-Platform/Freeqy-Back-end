using Freeqy.Domain.Kanban;
using Freeqy.Domain.Milestones;
using Freeqy.Domain.Projects;

namespace Freeqy.Application.UnitTests.Milestones;

public class MilestoneDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
    private const string ProfEmail = "PROF@UNI.EDU";
    private readonly Guid _owner = Guid.NewGuid();

    private Project NewProject(ProjectVisibility visibility = ProjectVisibility.Public) =>
        Project.CreateForUser(new ProjectDetails("Graduation", null, visibility, Guid.NewGuid(), [], Type: ProjectType.Graduation), _owner, Now);

    private ProjectActor Owner(Project project) => project.ActorFor(_owner, null);

    private Guid AddMember(Project project)
    {
        var member = Guid.NewGuid();
        var invitation = project.Invite(Owner(project), member, ProjectRole.Member, Now).Value;
        project.Accept(invitation.Id, member, Now).IsSuccess.ShouldBeTrue();
        return member;
    }

    private Guid AddSupervisor(Project project, string email = ProfEmail)
    {
        var supervisor = Guid.NewGuid();
        var invitation = project.InviteSupervisor(Owner(project), email.ToLowerInvariant(), email, Now).Value;
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(supervisor, null), email, Now).IsSuccess.ShouldBeTrue();
        return supervisor;
    }

    private static BoardScope Scope(Project project) => BoardScope.ForProject(project, null);

    // ---------- Supervisors ----------

    [Fact]
    public void A_supervisor_reads_a_private_project_but_is_not_a_member()
    {
        var project = NewProject(ProjectVisibility.Private);
        var supervisor = AddSupervisor(project);

        var actor = project.ActorFor(supervisor, null);
        actor.IsSupervisor.ShouldBeTrue();
        actor.Role.ShouldBeNull();
        actor.CanManage.ShouldBeFalse();
        project.IsVisibleTo(actor).ShouldBeTrue();
        project.Members.Count.ShouldBe(1);

        var scope = Scope(project);
        scope.CanRead(supervisor).ShouldBeTrue();
        scope.IsMember(supervisor).ShouldBeFalse();
        scope.CanChange(supervisor).ShouldBe(TaskErrors.NotAllowed);
        project.DomainEvents.OfType<SupervisorJoined>().ShouldHaveSingleItem().UserId.ShouldBe(supervisor);
    }

    [Fact]
    public void Only_managers_invite_and_supervisors_plus_pending_invitations_stay_within_two()
    {
        var project = NewProject();
        var member = AddMember(project);

        project.InviteSupervisor(project.ActorFor(member, null), "a@uni.edu", "A@UNI.EDU", Now).Error.ShouldBe(ProjectErrors.NotAllowed);

        AddSupervisor(project);
        var pending = project.InviteSupervisor(Owner(project), "b@uni.edu", "B@UNI.EDU", Now);
        pending.IsSuccess.ShouldBeTrue();
        project.InviteSupervisor(Owner(project), "b@uni.edu", "B@UNI.EDU", Now).Error.ShouldBe(ProjectErrors.AlreadyInvited);
        project.InviteSupervisor(Owner(project), "c@uni.edu", "C@UNI.EDU", Now).Error.ShouldBe(ProjectErrors.SupervisorsFull);

        // Cancelling frees the place again; expired invitations don't hold one
        project.CancelSupervisorInvitation(Owner(project), pending.Value.Id, Now).IsSuccess.ShouldBeTrue();
        project.InviteSupervisor(Owner(project), "c@uni.edu", "C@UNI.EDU", Now).IsSuccess.ShouldBeTrue();
        project.InviteSupervisor(Owner(project), "d@uni.edu", "D@UNI.EDU", Now + Project.SupervisorInvitationLifetime).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Accepting_needs_the_invited_email_a_live_invitation_and_a_non_member()
    {
        var project = NewProject();
        var member = AddMember(project);
        var invitation = project.InviteSupervisor(Owner(project), "prof@uni.edu", ProfEmail, Now).Value;

        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(Guid.NewGuid(), null), "OTHER@UNI.EDU", Now)
            .Error.ShouldBe(ProjectErrors.InvitationNotFound);
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(member, null), ProfEmail, Now)
            .Error.ShouldBe(ProjectErrors.AlreadyMember);
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(Guid.NewGuid(), null), ProfEmail, Now + TimeSpan.FromDays(15))
            .Error.ShouldBe(ProjectErrors.InvitationNotPending);

        project.DeclineSupervisorInvitation(invitation.Id, ProfEmail, Now).IsSuccess.ShouldBeTrue();
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(Guid.NewGuid(), null), ProfEmail, Now)
            .Error.ShouldBe(ProjectErrors.InvitationNotPending);
    }

    [Fact]
    public void Supervisors_leave_managers_remove_them_and_others_cannot()
    {
        var project = NewProject();
        var member = AddMember(project);
        var first = AddSupervisor(project, "A@UNI.EDU");
        var second = AddSupervisor(project, "B@UNI.EDU");

        project.RemoveSupervisor(project.ActorFor(member, null), first).Error.ShouldBe(ProjectErrors.NotAllowed);
        project.RemoveSupervisor(project.ActorFor(second, null), first).Error.ShouldBe(ProjectErrors.NotAllowed);

        project.RemoveSupervisor(project.ActorFor(first, null), first).IsSuccess.ShouldBeTrue();
        project.RemoveSupervisor(Owner(project), second).IsSuccess.ShouldBeTrue();
        project.Supervisors.ShouldBeEmpty();
        project.DomainEvents.OfType<SupervisorRemoved>().Select(e => e.RemovedById).ShouldBe([null, _owner]);
        project.RemoveSupervisor(Owner(project), second).Error.ShouldBe(ProjectErrors.SupervisorNotFound);
    }

    // ---------- Milestones ----------

    [Fact]
    public void The_graduation_template_has_seven_ordered_milestones_without_dates()
    {
        var projectId = Guid.NewGuid();
        var template = Milestone.ForGraduation(projectId);

        template.Select(m => m.Title).ShouldBe(["Proposal", "SRS", "Design", "Implementation", "Documentation", "Demo", "Defense"]);
        template.Select(m => m.Position).ShouldBe([0, 1, 2, 3, 4, 5, 6]);
        template.ShouldAllBe(m => m.ProjectId == projectId && m.DueDate == null && m.Status == MilestoneStatus.Planned);
    }

    [Fact]
    public void Only_managers_create_and_change_milestones()
    {
        var project = NewProject();
        var member = AddMember(project);
        var supervisor = AddSupervisor(project);
        var scope = Scope(project);
        var details = new MilestoneDetails(" SRS ", null, null, [new MilestoneDeliverableInput("Doc", "https://x.dev/srs")]);

        Milestone.Create(scope, member, details, -1).Error.ShouldBe(MilestoneErrors.NotAllowed);
        Milestone.Create(scope, supervisor, details, -1).Error.ShouldBe(MilestoneErrors.NotAllowed);
        Milestone.Create(scope, Guid.NewGuid(), details, -1).Error.ShouldBe(TaskErrors.NotAllowed);

        var milestone = Milestone.Create(scope, _owner, details, 4).Value;
        milestone.Title.ShouldBe("SRS");
        milestone.Position.ShouldBe(5);
        milestone.Deliverables.ShouldHaveSingleItem().Url.ShouldBe("https://x.dev/srs");

        milestone.Update(scope, _owner, new MilestoneDetails("SRS", "v2", null)).IsSuccess.ShouldBeTrue();
        milestone.Deliverables.ShouldHaveSingleItem();
        milestone.Update(scope, _owner, new MilestoneDetails("SRS", "v2", null, [])).IsSuccess.ShouldBeTrue();
        milestone.Deliverables.ShouldBeEmpty();
    }

    [Fact]
    public void The_review_flow_goes_through_submission_and_needs_a_comment_to_request_changes()
    {
        var project = NewProject();
        var member = AddMember(project);
        var supervisor = AddSupervisor(project);
        var scope = Scope(project);
        var milestone = Milestone.Create(scope, _owner, new MilestoneDetails("Demo", null, null), -1).Value;

        milestone.Review(scope, supervisor, true, null, Now).Error.ShouldBe(MilestoneErrors.NotSubmitted);
        milestone.Start(scope, _owner).IsSuccess.ShouldBeTrue();
        milestone.Start(scope, _owner).Error.ShouldBe(MilestoneErrors.InvalidTransition);
        milestone.Submit(scope, _owner, Now).IsSuccess.ShouldBeTrue();
        milestone.Status.ShouldBe(MilestoneStatus.Submitted);

        milestone.Review(scope, member, true, null, Now).Error.ShouldBe(MilestoneErrors.CannotReview);
        milestone.Review(scope, supervisor, false, "  ", Now).Error.ShouldBe(MilestoneErrors.CommentRequired);
        milestone.Review(scope, supervisor, false, "More tests", Now).IsSuccess.ShouldBeTrue();
        milestone.Status.ShouldBe(MilestoneStatus.ChangesRequested);

        milestone.Submit(scope, _owner, Now).IsSuccess.ShouldBeTrue();
        milestone.Review(scope, _owner, true, null, Now).IsSuccess.ShouldBeTrue();
        milestone.Status.ShouldBe(MilestoneStatus.Approved);
        milestone.ReviewedById.ShouldBe(_owner);
        milestone.DomainEvents.OfType<MilestoneReviewed>().Select(e => e.Approved).ShouldBe([false, true]);

        milestone.Submit(scope, _owner, Now).Error.ShouldBe(MilestoneErrors.InvalidTransition);
        milestone.Reopen(scope, _owner).IsSuccess.ShouldBeTrue();
        milestone.Status.ShouldBe(MilestoneStatus.InProgress);
        milestone.ReviewedById.ShouldBeNull();
    }

    [Fact]
    public void Completed_projects_make_milestones_read_only()
    {
        var project = NewProject();
        var supervisor = AddSupervisor(project);
        var milestone = Milestone.Create(Scope(project), _owner, new MilestoneDetails("Demo", null, null), -1).Value;
        milestone.Submit(Scope(project), _owner, Now).IsSuccess.ShouldBeTrue();

        project.ChangeStatus(Owner(project), ProjectStatus.Completed).IsSuccess.ShouldBeTrue();
        var scope = Scope(project);
        milestone.Review(scope, supervisor, true, null, Now).Error.ShouldBe(TaskErrors.BoardReadOnly);
        milestone.Update(scope, _owner, new MilestoneDetails("x", null, null)).Error.ShouldBe(TaskErrors.BoardReadOnly);
        MilestoneComment.Post(scope, milestone, supervisor, "hi", Now).Error.ShouldBe(TaskErrors.BoardReadOnly);
    }

    [Fact]
    public void Comments_come_from_members_and_supervisors_and_the_author_or_a_manager_deletes_them()
    {
        var project = NewProject();
        var member = AddMember(project);
        var supervisor = AddSupervisor(project);
        var scope = Scope(project);
        var milestone = Milestone.Create(scope, _owner, new MilestoneDetails("Demo", null, null), -1).Value;

        MilestoneComment.Post(scope, milestone, Guid.NewGuid(), "hi", Now).Error.ShouldBe(TaskErrors.NotAllowed);
        var comment = MilestoneComment.Post(scope, milestone, supervisor, " Nice ", Now).Value;
        comment.Content.ShouldBe("Nice");

        comment.Delete(scope, member).Error.ShouldBe(MilestoneErrors.CannotDeleteComment);
        comment.Delete(scope, supervisor).IsSuccess.ShouldBeTrue();
        comment.Delete(scope, _owner).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_reminder_goes_out_once_for_an_unapproved_milestone_due_soon()
    {
        var project = NewProject();
        var scope = Scope(project);
        var today = DateOnly.FromDateTime(Now);
        var due = Milestone.Create(scope, _owner, new MilestoneDetails("Demo", null, today), -1).Value;
        var later = Milestone.Create(scope, _owner, new MilestoneDetails("Defense", null, today.AddDays(10)), 0).Value;

        later.SendReminderIfDue(Now, TimeSpan.FromHours(24)).ShouldBeFalse();
        due.SendReminderIfDue(Now, TimeSpan.FromHours(24)).ShouldBeTrue();
        due.SendReminderIfDue(Now, TimeSpan.FromHours(24)).ShouldBeFalse();
        due.DomainEvents.OfType<MilestoneDueSoon>().ShouldHaveSingleItem();

        // Moving the date re-arms the reminder
        due.Update(scope, _owner, new MilestoneDetails("Demo", null, today.AddDays(1))).IsSuccess.ShouldBeTrue();
        due.ReminderSentAt.ShouldBeNull();
    }
}
