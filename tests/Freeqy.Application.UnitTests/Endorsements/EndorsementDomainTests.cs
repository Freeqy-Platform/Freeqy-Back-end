using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Projects;

namespace Freeqy.Application.UnitTests.Endorsements;

public class EndorsementDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private const string Text = "Shipped the whole auth flow and reviewed every PR carefully.";
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _author = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();

    private Endorsement Create(params Guid[] skills) =>
        Endorsement.Create(_projectId, _author, EndorserRole.Lead, _member, $"  {Text}  ", skills, Now);

    // ---------- Create ----------

    [Fact]
    public void A_new_endorsement_is_pending_and_raises_an_event()
    {
        var skill = Guid.NewGuid();
        var endorsement = Create(skill, skill);

        (endorsement.Status, endorsement.IsHidden, endorsement.Text, endorsement.AuthorRole)
            .ShouldBe((EndorsementStatus.Pending, false, Text, EndorserRole.Lead));
        endorsement.Skills.ShouldHaveSingleItem().SkillId.ShouldBe(skill);
        endorsement.DomainEvents.ShouldHaveSingleItem()
            .ShouldBe(new EndorsementSubmitted(endorsement.Id, _projectId, _author, _member, IsEdit: false));
    }

    [Fact]
    public void More_than_three_skills_are_refused() =>
        Should.Throw<ArgumentException>(() => Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));

    // ---------- Answer ----------

    [Fact]
    public void Only_the_endorsed_user_accepts_and_only_once()
    {
        var endorsement = Create();
        endorsement.ClearDomainEvents();

        endorsement.Accept(_author, Now).Error.ShouldBe(EndorsementErrors.NotEndorsedUser);
        endorsement.Accept(_member, Now).IsSuccess.ShouldBeTrue();
        (endorsement.Status, endorsement.RespondedAt).ShouldBe((EndorsementStatus.Accepted, Now));
        endorsement.DomainEvents.ShouldHaveSingleItem().ShouldBe(new EndorsementAccepted(endorsement.Id, _projectId, _author, _member));

        endorsement.Accept(_member, Now).Error.ShouldBe(EndorsementErrors.NotPending);
        endorsement.Decline(_member, Now).Error.ShouldBe(EndorsementErrors.NotPending);
    }

    [Fact]
    public void Declining_raises_nothing()
    {
        var endorsement = Create();
        endorsement.ClearDomainEvents();

        endorsement.Decline(_member, Now).IsSuccess.ShouldBeTrue();
        endorsement.Status.ShouldBe(EndorsementStatus.Declined);
        endorsement.DomainEvents.ShouldBeEmpty();
    }

    // ---------- Hide ----------

    [Fact]
    public void Only_an_accepted_endorsement_can_be_hidden_by_the_endorsed_user()
    {
        var endorsement = Create();
        endorsement.SetHidden(_member, true).Error.ShouldBe(EndorsementErrors.NotAccepted);

        endorsement.Accept(_member, Now);
        endorsement.SetHidden(_author, true).Error.ShouldBe(EndorsementErrors.NotEndorsedUser);
        endorsement.SetHidden(_member, true).IsSuccess.ShouldBeTrue();
        endorsement.SetHidden(_member, true).IsSuccess.ShouldBeTrue();
        endorsement.IsHidden.ShouldBeTrue();
        endorsement.SetHidden(_member, false).IsSuccess.ShouldBeTrue();
        endorsement.IsHidden.ShouldBeFalse();
    }

    // ---------- Edit and delete ----------

    [Fact]
    public void Editing_goes_back_to_pending_and_shows_it_again()
    {
        var kept = Guid.NewGuid();
        var dropped = Guid.NewGuid();
        var added = Guid.NewGuid();
        var endorsement = Create(kept, dropped);
        endorsement.Accept(_member, Now);
        endorsement.SetHidden(_member, true);
        endorsement.ClearDomainEvents();

        endorsement.Edit(_member, Text, [], Now).Error.ShouldBe(EndorsementErrors.NotAuthor);
        endorsement.Edit(_author, "Rewritten: led the API design and mentored two juniors.", [kept, added], Now.AddDays(1)).IsSuccess.ShouldBeTrue();

        (endorsement.Status, endorsement.IsHidden, endorsement.RespondedAt, endorsement.UpdatedAt)
            .ShouldBe((EndorsementStatus.Pending, false, (DateTime?)null, Now.AddDays(1)));
        endorsement.Skills.Select(s => s.SkillId).ShouldBe([kept, added], ignoreOrder: true);
        endorsement.DomainEvents.ShouldHaveSingleItem().ShouldBe(new EndorsementSubmitted(endorsement.Id, _projectId, _author, _member, IsEdit: true));
    }

    [Fact]
    public void Only_the_writer_deletes()
    {
        var endorsement = Create();
        endorsement.CanDelete(_author).IsSuccess.ShouldBeTrue();
        endorsement.CanDelete(_member).Error.ShouldBe(EndorsementErrors.NotAuthor);
        endorsement.Involves(_member).ShouldBeTrue();
        endorsement.Involves(Guid.NewGuid()).ShouldBeFalse();
    }

    // ---------- Who writes ----------

    private static (Project Project, Guid Owner) NewProject(ProjectStatus status)
    {
        var owner = Guid.NewGuid();
        var project = Project.CreateForUser(new ProjectDetails("Freeqy", null, ProjectVisibility.Public, Guid.NewGuid(), []), owner, Now);
        if (status != ProjectStatus.Planning)
            project.ChangeStatus(project.ActorFor(owner, null), status).IsSuccess.ShouldBeTrue();
        return (project, owner);
    }

    [Theory]
    [InlineData(ProjectStatus.Active, true)]
    [InlineData(ProjectStatus.Completed, true)]
    [InlineData(ProjectStatus.Planning, false)]
    [InlineData(ProjectStatus.Archived, false)]
    public void Endorsements_are_written_on_active_or_completed_projects(ProjectStatus status, bool allowed)
    {
        var (project, owner) = NewProject(status);
        var result = EndorsementRules.CanWrite(project, project.ActorFor(owner, null), Guid.NewGuid(), isOrWasMember: true);

        if (allowed)
            result.Value.ShouldBe(EndorserRole.Owner);
        else
            result.Error.ShouldBe(EndorsementErrors.ProjectNotEligible);
    }

    [Fact]
    public void Members_outsiders_self_and_strangers_are_refused()
    {
        var (project, owner) = NewProject(ProjectStatus.Active);
        var actor = project.ActorFor(owner, null);

        EndorsementRules.CanWrite(project, project.ActorFor(Guid.NewGuid(), null), Guid.NewGuid(), true).Error.ShouldBe(EndorsementErrors.NotAllowed);
        EndorsementRules.CanWrite(project, actor, owner, true).Error.ShouldBe(EndorsementErrors.CannotEndorseSelf);
        EndorsementRules.CanWrite(project, actor, Guid.NewGuid(), isOrWasMember: false).Error.ShouldBe(EndorsementErrors.MemberNotFound);
    }

    [Fact]
    public void Only_owners_leads_and_supervisors_have_an_endorser_role()
    {
        var (project, owner) = NewProject(ProjectStatus.Active);
        EndorsementRules.RoleOf(project.ActorFor(owner, null)).ShouldBe(EndorserRole.Owner);
        EndorsementRules.RoleOf(project.ActorFor(Guid.NewGuid(), null)).ShouldBeNull();

        var supervisor = Guid.NewGuid();
        const string email = "prof@uni.test";
        var invitation = project.InviteSupervisor(project.ActorFor(owner, null), email, email.ToUpperInvariant(), Now).Value;
        project.AcceptSupervisorInvitation(invitation.Id, project.ActorFor(supervisor, null), email.ToUpperInvariant(), Now).IsSuccess.ShouldBeTrue();
        EndorsementRules.RoleOf(project.ActorFor(supervisor, null)).ShouldBe(EndorserRole.Supervisor);
    }
}
