using Freeqy.Domain.Activities;
using Freeqy.Domain.Portfolios;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Users;

namespace Freeqy.Application.UnitTests.Portfolios;

public class PortfolioDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _me = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();

    private static DateTime At(int minutes) => Now.AddMinutes(minutes);

    private ActivityEntry Joined(Guid userId, ProjectRole role, int minute) =>
        ActivityEntry.ForMember(_projectId, ActivityType.MemberJoined, userId, null, At(minute), role.ToString());

    private ActivityEntry RoleChanged(Guid userId, ProjectRole role, int minute) =>
        ActivityEntry.ForMember(_projectId, ActivityType.MemberRoleChanged, _owner, userId, At(minute), role.ToString());

    private ActivityEntry Milestone(ActivityType type, Guid actor, Guid milestoneId, int minute) =>
        ActivityEntry.ForMilestone(_projectId, type, actor, milestoneId, "SRS", At(minute));

    // ---------- Which projects show ----------

    [Theory]
    [InlineData(ProjectVisibility.Public, ProjectStatus.Active, true)]
    [InlineData(ProjectVisibility.Public, ProjectStatus.Completed, true)]
    [InlineData(ProjectVisibility.Public, ProjectStatus.Planning, false)]
    [InlineData(ProjectVisibility.Public, ProjectStatus.Archived, false)]
    [InlineData(ProjectVisibility.Private, ProjectStatus.Completed, false)]
    [InlineData(ProjectVisibility.Private, ProjectStatus.Active, false)]
    public void Only_public_active_or_completed_projects_show(ProjectVisibility visibility, ProjectStatus status, bool shown) =>
        PortfolioRules.IsShown(visibility, status).ShouldBe(shown);

    // ---------- Last role ----------

    [Fact]
    public void A_former_member_keeps_the_latest_role_change()
    {
        var entries = new[]
        {
            Joined(_me, ProjectRole.Member, 0),
            RoleChanged(_me, ProjectRole.Lead, 5),
            RoleChanged(_me, ProjectRole.Member, 10),
            RoleChanged(Guid.NewGuid(), ProjectRole.Lead, 15)
        };

        PortfolioRules.LastRole(entries, _me).ShouldBe(ProjectRole.Member);
        PortfolioRules.LastRole(entries.Take(2), _me).ShouldBe(ProjectRole.Lead);
    }

    [Fact]
    public void Without_a_role_change_the_join_role_counts() =>
        PortfolioRules.LastRole([Joined(_me, ProjectRole.Lead, 0), Joined(Guid.NewGuid(), ProjectRole.Member, 1)], _me)
            .ShouldBe(ProjectRole.Lead);

    [Fact]
    public void The_creator_who_left_was_a_lead() =>
        PortfolioRules.LastRole([ActivityEntry.ForProject(_projectId, ActivityType.ProjectCreated, _me, Now)], _me)
            .ShouldBe(ProjectRole.Lead);

    [Fact]
    public void With_nothing_known_or_an_unreadable_detail_the_role_is_member()
    {
        PortfolioRules.LastRole([], _me).ShouldBe(ProjectRole.Member);
        PortfolioRules.LastRole([ActivityEntry.ForMember(_projectId, ActivityType.MemberJoined, _me, null, Now)], _me)
            .ShouldBe(ProjectRole.Member);
        PortfolioRules.LastRole([Joined(_me, ProjectRole.Owner, 0)], _me).ShouldBe(ProjectRole.Member);
    }

    // ---------- Milestone credit ----------

    [Fact]
    public void An_approval_goes_to_the_latest_submitter()
    {
        var srs = Guid.NewGuid();
        var design = Guid.NewGuid();
        var other = Guid.NewGuid();
        var entries = new[]
        {
            // SRS: I submit, changes requested, someone else resubmits, approved -> theirs
            Milestone(ActivityType.MilestoneSubmitted, _me, srs, 0),
            Milestone(ActivityType.MilestoneChangesRequested, _owner, srs, 1),
            Milestone(ActivityType.MilestoneSubmitted, other, srs, 2),
            Milestone(ActivityType.MilestoneApproved, _owner, srs, 3),

            // Design: I submit twice, approved -> mine, counted once
            Milestone(ActivityType.MilestoneSubmitted, _me, design, 4),
            Milestone(ActivityType.MilestoneSubmitted, _me, design, 5),
            Milestone(ActivityType.MilestoneApproved, _owner, design, 6)
        };

        PortfolioRules.MilestoneCreditFor(entries, _me).ShouldBe(new MilestoneCredit(Submitted: 2, Approved: 1));
        PortfolioRules.MilestoneCreditFor(entries, other).ShouldBe(new MilestoneCredit(Submitted: 1, Approved: 1));
    }

    [Fact]
    public void Order_comes_from_the_time_not_the_list()
    {
        var srs = Guid.NewGuid();
        var entries = new[]
        {
            Milestone(ActivityType.MilestoneApproved, _owner, srs, 10),
            Milestone(ActivityType.MilestoneSubmitted, _me, srs, 1)
        };

        PortfolioRules.MilestoneCreditFor(entries, _me).ShouldBe(new MilestoneCredit(1, 1));
    }

    [Fact]
    public void An_approval_without_a_submission_credits_nobody()
    {
        var entries = new[] { Milestone(ActivityType.MilestoneApproved, _owner, Guid.NewGuid(), 0) };

        PortfolioRules.MilestoneCreditFor(entries, _me).ShouldBe(new MilestoneCredit(0, 0));
        PortfolioRules.MilestoneCreditFor(entries, _owner).ShouldBe(new MilestoneCredit(0, 0));
    }

    // ---------- Settings ----------

    [Fact]
    public void A_portfolio_can_be_made_private_and_public_again()
    {
        var user = User.Create("me@freeqy.test", "me", "Mona", "Adel");
        user.IsPortfolioPrivate.ShouldBeFalse();

        user.SetPortfolioPrivate(true);
        user.IsPortfolioPrivate.ShouldBeTrue();
        user.SetPortfolioPrivate(false);
        user.IsPortfolioPrivate.ShouldBeFalse();
    }

    [Fact]
    public void A_hidden_project_records_who_hid_it_and_when()
    {
        var hidden = PortfolioHiddenProject.Create(_me, _projectId, Now);

        (hidden.UserId, hidden.ProjectId, hidden.HiddenAt).ShouldBe((_me, _projectId, Now));
        hidden.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public void Joining_by_invitation_carries_the_invited_role()
    {
        var project = Project.CreateForUser(new ProjectDetails("Freeqy", null, ProjectVisibility.Public, Guid.NewGuid(), []), _owner, Now);
        var owner = project.ActorFor(_owner, null);

        var invitation = project.Invite(owner, _me, ProjectRole.Lead, Now).Value;
        project.Accept(invitation.Id, _me, Now).IsSuccess.ShouldBeTrue();

        project.DomainEvents.OfType<ProjectMemberJoined>().ShouldHaveSingleItem().Role.ShouldBe(ProjectRole.Lead);
    }
}
