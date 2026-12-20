using Freeqy.Domain.Activities;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;

namespace Freeqy.Domain.Portfolios;

public static class PortfolioErrors
{
    public static readonly Error NotFound = Error.NotFound("Portfolio.NotFound", "Portfolio not found.");

    public static readonly Error ProjectNotFound =
        Error.NotFound("Portfolio.ProjectNotFound", "This project isn't on your portfolio.");
}

/// <summary>A project the user chose to keep off their public portfolio. They still see it on their own.</summary>
public sealed class PortfolioHiddenProject : Entity
{
    private PortfolioHiddenProject() { }

    public Guid UserId { get; private set; }
    public Guid ProjectId { get; private set; }
    public DateTime HiddenAt { get; private set; }

    public static PortfolioHiddenProject Create(Guid userId, Guid projectId, DateTime now) =>
        new() { UserId = userId, ProjectId = projectId, HiddenAt = now };
}

/// <summary>What a member did for one project's milestones, from its activity log.</summary>
/// <param name="Submitted">Distinct milestones the member submitted at least once.</param>
/// <param name="Approved">Distinct milestones approved while the member's submission was the latest one.</param>
public sealed record MilestoneCredit(int Submitted, int Approved);

/// <summary>
/// How a portfolio reads the activity log. Rules:
/// <list type="bullet">
/// <item>Only Public, live projects that are Active or Completed are shown (the handlers filter them).</item>
/// <item>A former member's role is the last one the log knows for them: a role change, else the role they joined
/// with, else Lead when they created the project (a creator can only leave a team-owned project, where they were
/// Lead), else Member.</item>
/// <item>An approval is credited to whoever made the latest submission of that milestone before it.</item>
/// </list>
/// </summary>
public static class PortfolioRules
{
    public static readonly ProjectStatus[] ShownStatuses = [ProjectStatus.Active, ProjectStatus.Completed];

    public static bool IsShown(ProjectVisibility visibility, ProjectStatus status) =>
        visibility == ProjectVisibility.Public && ShownStatuses.Contains(status);

    /// <summary>
    /// The last role of <paramref name="userId"/> in a project they left. <paramref name="entries"/> are that project's
    /// entries; the ones about other people are ignored.
    /// </summary>
    public static ProjectRole LastRole(IEnumerable<ActivityEntry> entries, Guid userId)
    {
        var latest = entries
            .Where(e =>
                (e.Type == ActivityType.MemberRoleChanged && e.TargetUserId == userId) ||
                (e.Type is ActivityType.MemberJoined or ActivityType.ProjectCreated && e.ActorId == userId))
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.CreatedAt)
            .LastOrDefault();

        if (latest is null)
            return ProjectRole.Member;

        if (latest.Type == ActivityType.ProjectCreated)
            return ProjectRole.Lead;

        return Enum.TryParse<ProjectRole>(latest.Detail, out var role) && role is ProjectRole.Lead or ProjectRole.Member
            ? role
            : ProjectRole.Member;
    }

    /// <summary>
    /// Milestones <paramref name="userId"/> submitted and got approved. <paramref name="entries"/> are one project's
    /// milestone entries (others are ignored).
    /// </summary>
    public static MilestoneCredit MilestoneCreditFor(IEnumerable<ActivityEntry> entries, Guid userId)
    {
        var lastSubmitter = new Dictionary<Guid, Guid>();
        var submitted = new HashSet<Guid>();
        var approved = new HashSet<Guid>();

        foreach (var e in entries.Where(e => e.MilestoneId is not null).OrderBy(e => e.OccurredAt).ThenBy(e => e.CreatedAt))
        {
            var milestoneId = e.MilestoneId!.Value;
            switch (e.Type)
            {
                case ActivityType.MilestoneSubmitted:
                    lastSubmitter[milestoneId] = e.ActorId;
                    if (e.ActorId == userId)
                        submitted.Add(milestoneId);
                    break;
                case ActivityType.MilestoneApproved when lastSubmitter.GetValueOrDefault(milestoneId) == userId:
                    approved.Add(milestoneId);
                    break;
            }
        }

        return new MilestoneCredit(submitted.Count, approved.Count);
    }
}
