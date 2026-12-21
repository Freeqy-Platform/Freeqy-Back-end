using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Endorsements;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Activities;
using Freeqy.Domain.Common;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Portfolios;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Portfolios;

/// <summary>
/// A user's portfolio: their public projects (Active or Completed) with role and contribution, the projects they
/// supervised, and the technologies used. Never includes the email or phone number. <paramref name="IsPrivate"/> is
/// only ever true on the owner's own view.
/// </summary>
public sealed record PortfolioResponse(
    Guid UserId,
    string UserName,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    string? BannerPhotoUrl,
    string? Summary,
    string? University,
    string? Faculty,
    int? GraduationYear,
    bool IsPrivate,
    PortfolioTotalsResponse Totals,
    List<PortfolioProjectResponse> Projects,
    List<SupervisedProjectResponse> Supervised,
    List<PortfolioTechnologyResponse> Technologies,
    List<PortfolioEndorsementResponse> Endorsements);

/// <summary>Sums over the member projects shown (hidden ones are left out of the public view).</summary>
public sealed record PortfolioTotalsResponse(
    int Projects,
    int CompletedProjects,
    int TasksCompleted,
    int TasksCreated,
    int MilestonesSubmitted,
    int MilestonesApproved,
    int SupervisedProjects,
    int Endorsements);

/// <summary>
/// A project the user is or was a member of. <paramref name="Role"/> is the current role, or the last one for
/// former members. <paramref name="Team"/> is set only for a project owned by a public team.
/// <paramref name="Endorsements"/>: the accepted endorsements of the user on this project.
/// <paramref name="HasShowcase"/>: the project's showcase is live (<paramref name="ShowcaseCoverUrl"/> is its cover image).
/// </summary>
public sealed record PortfolioProjectResponse(
    Guid ProjectId,
    string Name,
    string? Description,
    ProjectStatus Status,
    ProjectType Type,
    string? Category,
    DateOnly? StartDate,
    DateOnly? EndDate,
    ProjectRole Role,
    bool IsCurrentMember,
    PortfolioTeamResponse? Team,
    List<PortfolioTechnologyRefResponse> Technologies,
    ContributionResponse Contribution,
    bool IsHidden,
    List<PortfolioEndorsementResponse> Endorsements,
    bool HasShowcase,
    string? ShowcaseCoverUrl);

/// <summary>
/// Counted from the activity log. <paramref name="TasksCompleted"/>: distinct tasks the user moved to Done.
/// <paramref name="MilestonesSubmitted"/>/<paramref name="MilestonesApproved"/>: distinct milestones.
/// <paramref name="TotalActivity"/>: every entry by the user (a merged run of task moves counts once).
/// </summary>
public sealed record ContributionResponse(int TasksCompleted, int TasksCreated, int MilestonesSubmitted, int MilestonesApproved, int TotalActivity);

/// <summary>A project the user supervises or supervised. <paramref name="MilestonesReviewed"/> counts approvals and change requests.</summary>
public sealed record SupervisedProjectResponse(
    Guid ProjectId,
    string Name,
    string? Description,
    ProjectStatus Status,
    ProjectType Type,
    string? Category,
    DateOnly? StartDate,
    DateOnly? EndDate,
    bool IsCurrentSupervisor,
    PortfolioTeamResponse? Team,
    List<PortfolioTechnologyRefResponse> Technologies,
    int MilestonesReviewed,
    bool IsHidden,
    bool HasShowcase,
    string? ShowcaseCoverUrl);

public sealed record PortfolioTeamResponse(Guid TeamId, string Name);

/// <summary>
/// An accepted endorsement on a portfolio project. <paramref name="IsHidden"/> is only ever true on the owner's view
/// (the endorsement or its project is hidden).
/// </summary>
public sealed record PortfolioEndorsementResponse(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    EndorsementPersonResponse Author,
    EndorserRole AuthorRole,
    string Text,
    IReadOnlyList<EndorsementSkillResponse> Skills,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    bool IsHidden);

/// <summary>A current or former member of one project, with what the log credits them for.</summary>
internal sealed record ProjectMemberContribution(
    Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, ProjectRole Role, bool IsCurrentMember,
    ContributionResponse Contribution);

public sealed record PortfolioTechnologyRefResponse(Guid TechnologyId, string Name);

/// <summary>A technology of the member projects shown, with how many of them use it.</summary>
public sealed record PortfolioTechnologyResponse(Guid TechnologyId, string Name, int ProjectCount);

// ---------- Queries ----------

/// <summary>
/// Anyone (signed in or not) reads a portfolio by username. A missing, unconfirmed, blocked or private account gives
/// 404, and so does a user the signed-in caller blocked or was blocked by. Hidden projects are left out.
/// </summary>
public sealed record GetPortfolioQuery(string UserName) : IQuery<PortfolioResponse>;

internal sealed class GetPortfolioQueryValidator : AbstractValidator<GetPortfolioQuery>
{
    public GetPortfolioQueryValidator() => RuleFor(x => x.UserName).NotEmpty().MaximumLength(256);
}

public sealed class GetPortfolioQueryHandler(IApplicationDbContext db, UserManager<User> userManager, ICurrentUser currentUser)
    : IQueryHandler<GetPortfolioQuery, PortfolioResponse>
{
    public async ValueTask<Result<PortfolioResponse>> Handle(GetPortfolioQuery query, CancellationToken cancellationToken)
    {
        var normalized = userManager.NormalizeName(query.UserName.Trim());
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.NormalizedUserName == normalized && u.EmailConfirmed && u.BlockedAt == null, cancellationToken);

        if (user is null || user.IsPortfolioPrivate)
            return PortfolioErrors.NotFound;

        if (currentUser.Id is { } me && await db.IsBlockedBetweenAsync(me, user.Id, cancellationToken))
            return PortfolioErrors.NotFound;

        return await PortfolioReader.BuildAsync(db, user, ownerView: false, cancellationToken);
    }
}

/// <summary>The caller's own portfolio, hidden projects included (flagged), even when it is private.</summary>
public sealed record GetMyPortfolioQuery : IQuery<PortfolioResponse>;

public sealed class GetMyPortfolioQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetMyPortfolioQuery, PortfolioResponse>
{
    public async ValueTask<Result<PortfolioResponse>> Handle(GetMyPortfolioQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        return await PortfolioReader.BuildAsync(db, user, ownerView: true, cancellationToken);
    }
}

// ---------- Commands ----------

/// <summary>Makes the whole portfolio private (404 to everyone else) or public again.</summary>
public sealed record SetPortfolioVisibilityCommand(bool IsPrivate) : ICommand;

public sealed class SetPortfolioVisibilityCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<SetPortfolioVisibilityCommand>
{
    public async ValueTask<Result> Handle(SetPortfolioVisibilityCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        user.SetPortfolioPrivate(command.IsPrivate);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Keeps a project off the public portfolio. It must be one the portfolio would show. Hiding twice is fine.</summary>
public sealed record HidePortfolioProjectCommand(Guid ProjectId) : ICommand;

internal sealed class HidePortfolioProjectCommandValidator : AbstractValidator<HidePortfolioProjectCommand>
{
    public HidePortfolioProjectCommandValidator() => RuleFor(x => x.ProjectId).NotEmpty();
}

public sealed class HidePortfolioProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<HidePortfolioProjectCommand>
{
    public async ValueTask<Result> Handle(HidePortfolioProjectCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var candidates = await PortfolioReader.LoadCandidatesAsync(db, userId, cancellationToken);
        if (!candidates.All.Contains(command.ProjectId))
            return PortfolioErrors.ProjectNotFound;

        var alreadyHidden = await db.PortfolioHiddenProjects
            .AnyAsync(h => h.UserId == userId && h.ProjectId == command.ProjectId, cancellationToken);
        if (alreadyHidden)
            return Result.Success();

        db.PortfolioHiddenProjects.Add(PortfolioHiddenProject.Create(userId, command.ProjectId, timeProvider.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Shows a hidden project on the public portfolio again. Showing one that isn't hidden is fine.</summary>
public sealed record ShowPortfolioProjectCommand(Guid ProjectId) : ICommand;

internal sealed class ShowPortfolioProjectCommandValidator : AbstractValidator<ShowPortfolioProjectCommand>
{
    public ShowPortfolioProjectCommandValidator() => RuleFor(x => x.ProjectId).NotEmpty();
}

public sealed class ShowPortfolioProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ShowPortfolioProjectCommand>
{
    public async ValueTask<Result> Handle(ShowPortfolioProjectCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var hidden = await db.PortfolioHiddenProjects
            .FirstOrDefaultAsync(h => h.UserId == userId && h.ProjectId == command.ProjectId, cancellationToken);

        if (hidden is not null)
        {
            db.PortfolioHiddenProjects.Remove(hidden);
            await db.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }

        var candidates = await PortfolioReader.LoadCandidatesAsync(db, userId, cancellationToken);
        return candidates.All.Contains(command.ProjectId) ? Result.Success() : PortfolioErrors.ProjectNotFound;
    }
}

// ---------- Reading ----------

internal static class PortfolioReader
{
    private static readonly ActivityType[] ReviewTypes = [ActivityType.MilestoneApproved, ActivityType.MilestoneChangesRequested];
    private static readonly ActivityType[] SubmissionTypes = [ActivityType.MilestoneSubmitted, ActivityType.MilestoneApproved];
    private static readonly ActivityType[] RoleTypes = [ActivityType.MemberJoined, ActivityType.ProjectCreated];

    /// <summary>The projects a portfolio may show (hidden ones included): current and former memberships and supervisions.</summary>
    public sealed record Candidates(
        Dictionary<Guid, ProjectRole> CurrentMember,
        HashSet<Guid> FormerMember,
        HashSet<Guid> CurrentSupervised,
        HashSet<Guid> FormerSupervised,
        List<ShownProject> Projects)
    {
        public HashSet<Guid> All { get; } = Projects.Select(p => p.Id).ToHashSet();

        public bool IsMemberProject(Guid id) => CurrentMember.ContainsKey(id) || FormerMember.Contains(id);

        public bool IsSupervisedProject(Guid id) => CurrentSupervised.Contains(id) || FormerSupervised.Contains(id);
    }

    public sealed record ShownProject(
        Guid Id,
        string Name,
        string? Description,
        ProjectStatus Status,
        ProjectType Type,
        Guid CategoryId,
        DateOnly? StartDate,
        DateOnly? EndDate,
        Guid? OwnerTeamId,
        DateTime CreatedAt);

    public static async Task<Candidates> LoadCandidatesAsync(IApplicationDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        var currentMember = await db.ProjectMembers.AsNoTracking()
            .Where(m => m.UserId == userId)
            .ToDictionaryAsync(m => m.ProjectId, m => m.Role, cancellationToken);

        var formerMember = (await db.ActivityEntries.AsNoTracking()
                .Where(e => (e.Type == ActivityType.MemberLeft && e.ActorId == userId) ||
                            (e.Type == ActivityType.MemberRemoved && e.TargetUserId == userId))
                .Select(e => e.ProjectId).Distinct()
                .ToListAsync(cancellationToken))
            .Where(id => !currentMember.ContainsKey(id))
            .ToHashSet();

        var currentSupervised = (await db.ProjectSupervisors.AsNoTracking()
            .Where(s => s.UserId == userId).Select(s => s.ProjectId)
            .ToListAsync(cancellationToken)).ToHashSet();

        var formerSupervised = (await db.ActivityEntries.AsNoTracking()
                .Where(e => (e.Type == ActivityType.SupervisorLeft && e.ActorId == userId) ||
                            (e.Type == ActivityType.SupervisorRemoved && e.TargetUserId == userId))
                .Select(e => e.ProjectId).Distinct()
                .ToListAsync(cancellationToken))
            .Where(id => !currentSupervised.Contains(id))
            .ToHashSet();

        var ids = currentMember.Keys.Concat(formerMember).Concat(currentSupervised).Concat(formerSupervised).Distinct().ToList();
        var statuses = PortfolioRules.ShownStatuses.ToList();

        // The soft-delete filter drops deleted projects; private ones never leave this query
        List<ShownProject> projects = ids.Count == 0
            ? []
            : await db.Projects.AsNoTracking()
                .Where(p => ids.Contains(p.Id) && p.Visibility == ProjectVisibility.Public && p.SuspendedAt == null && statuses.Contains(p.Status))
                .Select(p => new ShownProject(p.Id, p.Name, p.Description, p.Status, p.Type, p.CategoryId, p.StartDate, p.EndDate, p.OwnerTeamId, p.CreatedAt))
                .ToListAsync(cancellationToken);

        return new Candidates(currentMember, formerMember, currentSupervised, formerSupervised, projects);
    }

    public static async Task<PortfolioResponse> BuildAsync(IApplicationDbContext db, User user, bool ownerView, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        var candidates = await LoadCandidatesAsync(db, userId, cancellationToken);

        var hidden = (await db.PortfolioHiddenProjects.AsNoTracking()
            .Where(h => h.UserId == userId).Select(h => h.ProjectId)
            .ToListAsync(cancellationToken)).ToHashSet();

        var projects = candidates.Projects
            .Where(p => ownerView || !hidden.Contains(p.Id))
            .OrderBy(p => p.Status == ProjectStatus.Completed ? 0 : 1)
            .ThenByDescending(p => p.CreatedAt)
            .ToList();

        var memberIds = projects.Where(p => candidates.IsMemberProject(p.Id)).Select(p => p.Id).ToList();
        var supervisedIds = projects.Where(p => candidates.IsSupervisedProject(p.Id)).Select(p => p.Id).ToList();
        var allIds = projects.Select(p => p.Id).ToList();

        var categoryIds = projects.Select(p => p.CategoryId).Distinct().ToList();
        var categories = await db.Categories.AsNoTracking()
            .Where(c => categoryIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);

        // A private team's name never shows
        var teamIds = projects.Where(p => p.OwnerTeamId is not null).Select(p => p.OwnerTeamId!.Value).Distinct().ToList();
        var teams = await db.Teams.AsNoTracking()
            .Where(t => teamIds.Contains(t.Id) && t.Visibility == TeamVisibility.Public && t.SuspendedAt == null)
            .ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);

        var technologies = (await db.ProjectTechnologies.AsNoTracking()
                .Where(pt => allIds.Contains(pt.ProjectId))
                .Join(db.Technologies, pt => pt.TechnologyId, t => t.Id, (pt, t) => new { pt.ProjectId, t.Id, t.Name })
                .ToListAsync(cancellationToken))
            .ToLookup(t => t.ProjectId, t => new PortfolioTechnologyRefResponse(t.Id, t.Name));

        // Contribution, all from the activity log
        var counts = (await db.ActivityEntries.AsNoTracking()
                .Where(e => memberIds.Contains(e.ProjectId) && e.ActorId == userId)
                .GroupBy(e => new { e.ProjectId, e.Type })
                .Select(g => new { g.Key.ProjectId, g.Key.Type, Count = g.Count() })
                .ToListAsync(cancellationToken))
            .ToLookup(c => c.ProjectId);

        var completedTasks = (await db.ActivityEntries.AsNoTracking()
                .Where(e => memberIds.Contains(e.ProjectId) && e.ActorId == userId && e.Type == ActivityType.TaskCompleted)
                .Select(e => new { e.ProjectId, e.TaskId }).Distinct()
                .ToListAsync(cancellationToken))
            .GroupBy(t => t.ProjectId)
            .ToDictionary(g => g.Key, g => g.Count());

        var milestoneEntries = (await db.ActivityEntries.AsNoTracking()
                .Where(e => memberIds.Contains(e.ProjectId) && SubmissionTypes.Contains(e.Type))
                .ToListAsync(cancellationToken))
            .ToLookup(e => e.ProjectId);

        var formerIds = memberIds.Where(candidates.FormerMember.Contains).ToList();
        var roleEntries = formerIds.Count == 0
            ? Enumerable.Empty<ActivityEntry>().ToLookup(e => e.ProjectId)
            : (await db.ActivityEntries.AsNoTracking()
                .Where(e => formerIds.Contains(e.ProjectId) &&
                            ((e.Type == ActivityType.MemberRoleChanged && e.TargetUserId == userId) ||
                             (RoleTypes.Contains(e.Type) && e.ActorId == userId)))
                .ToListAsync(cancellationToken))
            .ToLookup(e => e.ProjectId);

        var reviews = await db.ActivityEntries.AsNoTracking()
            .Where(e => supervisedIds.Contains(e.ProjectId) && e.ActorId == userId && ReviewTypes.Contains(e.Type))
            .GroupBy(e => e.ProjectId)
            .Select(g => new { ProjectId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(r => r.ProjectId, r => r.Count, cancellationToken);

        // Accepted endorsements on the member projects shown, by writers who aren't blocked (by an admin, or with the user)
        var endorsementRows = memberIds.Count == 0
            ? []
            : await db.Endorsements.AsNoTracking().Include(e => e.Skills)
                .Where(e => e.EndorsedUserId == userId && e.Status == EndorsementStatus.Accepted && memberIds.Contains(e.ProjectId) &&
                            (ownerView || !e.IsHidden) &&
                            db.Users.Any(u => u.Id == e.AuthorId && u.BlockedAt == null) &&
                            // The public view leaves out writers the user blocked or was blocked by, while the block lasts
                            (ownerView || !db.UserBlocks.Any(b => (b.BlockerId == e.AuthorId && b.BlockedId == userId) ||
                                                                  (b.BlockerId == userId && b.BlockedId == e.AuthorId))))
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .ToListAsync(cancellationToken);
        var authors = await EndorsementReader.PeopleAsync(db, endorsementRows.Select(e => e.AuthorId).Distinct().ToList(), cancellationToken);
        var skillNames = await EndorsementReader.SkillNamesAsync(db, endorsementRows, cancellationToken);
        var projectNames = projects.ToDictionary(p => p.Id, p => p.Name);
        var endorsements = endorsementRows.Select(e => new PortfolioEndorsementResponse(
            e.Id, e.ProjectId, projectNames[e.ProjectId], authors[e.AuthorId], e.AuthorRole, e.Text,
            EndorsementReader.SkillsOf(e, skillNames), e.CreatedAt, e.UpdatedAt, e.IsHidden || hidden.Contains(e.ProjectId))).ToList();
        var endorsementsByProject = endorsements.ToLookup(e => e.ProjectId);

        // Live showcases: published, on a Completed project (every project here is Public)
        var completedIds = projects.Where(p => p.Status == ProjectStatus.Completed).Select(p => p.Id).ToList();
        var showcaseCovers = completedIds.Count == 0
            ? []
            : (await db.ProjectShowcases.AsNoTracking()
                .Where(s => completedIds.Contains(s.ProjectId) && s.IsPublished)
                .Select(s => new { s.ProjectId, Cover = s.Images.Where(i => i.IsCover).Select(i => i.Url).FirstOrDefault() })
                .ToListAsync(cancellationToken))
            .ToDictionary(s => s.ProjectId, s => s.Cover);

        PortfolioTeamResponse? TeamOf(ShownProject p) =>
            p.OwnerTeamId is { } teamId && teams.TryGetValue(teamId, out var name) ? new PortfolioTeamResponse(teamId, name) : null;

        var memberProjects = projects.Where(p => candidates.IsMemberProject(p.Id)).Select(p =>
        {
            var byType = counts[p.Id].ToDictionary(c => c.Type, c => c.Count);
            var credit = PortfolioRules.MilestoneCreditFor(milestoneEntries[p.Id], userId);
            var isCurrent = candidates.CurrentMember.TryGetValue(p.Id, out var currentRole);
            var contribution = new ContributionResponse(
                completedTasks.GetValueOrDefault(p.Id),
                byType.GetValueOrDefault(ActivityType.TaskCreated),
                credit.Submitted,
                credit.Approved,
                byType.Values.Sum());

            return new PortfolioProjectResponse(
                p.Id, p.Name, p.Description, p.Status, p.Type, categories.GetValueOrDefault(p.CategoryId),
                p.StartDate, p.EndDate,
                isCurrent ? currentRole : PortfolioRules.LastRole(roleEntries[p.Id], userId),
                isCurrent, TeamOf(p), technologies[p.Id].ToList(), contribution, hidden.Contains(p.Id),
                endorsementsByProject[p.Id].ToList(), showcaseCovers.ContainsKey(p.Id), showcaseCovers.GetValueOrDefault(p.Id));
        }).ToList();

        var supervisedProjects = projects.Where(p => candidates.IsSupervisedProject(p.Id)).Select(p => new SupervisedProjectResponse(
            p.Id, p.Name, p.Description, p.Status, p.Type, categories.GetValueOrDefault(p.CategoryId),
            p.StartDate, p.EndDate, candidates.CurrentSupervised.Contains(p.Id), TeamOf(p), technologies[p.Id].ToList(),
            reviews.GetValueOrDefault(p.Id), hidden.Contains(p.Id), showcaseCovers.ContainsKey(p.Id), showcaseCovers.GetValueOrDefault(p.Id))).ToList();

        // Totals and technologies describe what the reader sees: hidden projects don't count on the owner's view either
        var counted = memberProjects.Where(p => !p.IsHidden).ToList();
        var totals = new PortfolioTotalsResponse(
            counted.Count,
            counted.Count(p => p.Status == ProjectStatus.Completed),
            counted.Sum(p => p.Contribution.TasksCompleted),
            counted.Sum(p => p.Contribution.TasksCreated),
            counted.Sum(p => p.Contribution.MilestonesSubmitted),
            counted.Sum(p => p.Contribution.MilestonesApproved),
            supervisedProjects.Count(p => !p.IsHidden),
            endorsements.Count(e => !e.IsHidden));

        var stack = counted
            .SelectMany(p => p.Technologies)
            .GroupBy(t => t.TechnologyId)
            .Select(g => new PortfolioTechnologyResponse(g.Key, g.First().Name, g.Count()))
            .OrderByDescending(t => t.ProjectCount).ThenBy(t => t.Name)
            .ToList();

        return new PortfolioResponse(
            user.Id, user.UserName ?? string.Empty, user.FirstName, user.LastName, user.PhotoUrl, user.BannerPhotoUrl, user.Summary,
            user.University, user.Faculty, user.GraduationYear,
            ownerView && user.IsPortfolioPrivate,
            totals, memberProjects, supervisedProjects, stack, endorsements);
    }

    /// <summary>
    /// The current and former members of one project with their role and contribution, for its showcase. Members with a
    /// private portfolio, a blocked or unconfirmed account, or who hid the project from their portfolio are left out.
    /// Current members first, then by role (Owner, Lead, Member), then by activity.
    /// </summary>
    public static async Task<List<ProjectMemberContribution>> ProjectMembersAsync(
        IApplicationDbContext db, Guid projectId, CancellationToken cancellationToken)
    {
        var current = await db.ProjectMembers.AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .ToDictionaryAsync(m => m.UserId, m => m.Role, cancellationToken);

        var former = (await db.ActivityEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId && (e.Type == ActivityType.MemberLeft || e.Type == ActivityType.MemberRemoved))
                .Select(e => e.Type == ActivityType.MemberLeft ? e.ActorId : e.TargetUserId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken))
            .Where(id => !current.ContainsKey(id))
            .ToList();

        var ids = current.Keys.Concat(former).ToList();
        var users = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.EmailConfirmed && u.BlockedAt == null && !u.IsPortfolioPrivate &&
                        !db.PortfolioHiddenProjects.Any(h => h.UserId == u.Id && h.ProjectId == projectId))
            .Select(u => new { u.Id, u.UserName, u.FirstName, u.LastName, u.PhotoUrl })
            .ToListAsync(cancellationToken);
        if (users.Count == 0)
            return [];

        var shownIds = users.Select(u => u.Id).ToList();
        var counts = (await db.ActivityEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId && shownIds.Contains(e.ActorId))
                .GroupBy(e => new { e.ActorId, e.Type })
                .Select(g => new { g.Key.ActorId, g.Key.Type, Count = g.Count() })
                .ToListAsync(cancellationToken))
            .ToLookup(c => c.ActorId);

        var completedTasks = (await db.ActivityEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId && shownIds.Contains(e.ActorId) && e.Type == ActivityType.TaskCompleted)
                .Select(e => new { e.ActorId, e.TaskId }).Distinct()
                .ToListAsync(cancellationToken))
            .GroupBy(t => t.ActorId)
            .ToDictionary(g => g.Key, g => g.Count());

        var milestoneEntries = await db.ActivityEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && SubmissionTypes.Contains(e.Type))
            .ToListAsync(cancellationToken);

        var formerShown = former.Where(shownIds.Contains).ToList();
        var roleEntries = formerShown.Count == 0
            ? []
            : await db.ActivityEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId &&
                            ((e.Type == ActivityType.MemberRoleChanged && formerShown.Contains(e.TargetUserId!.Value)) ||
                             (RoleTypes.Contains(e.Type) && formerShown.Contains(e.ActorId))))
                .ToListAsync(cancellationToken);

        return users.Select(u =>
            {
                var byType = counts[u.Id].ToDictionary(c => c.Type, c => c.Count);
                var credit = PortfolioRules.MilestoneCreditFor(milestoneEntries, u.Id);
                var isCurrent = current.TryGetValue(u.Id, out var role);
                return new ProjectMemberContribution(
                    u.Id, u.UserName ?? string.Empty, u.FirstName, u.LastName, u.PhotoUrl,
                    isCurrent ? role : PortfolioRules.LastRole(roleEntries, u.Id),
                    isCurrent,
                    new ContributionResponse(
                        completedTasks.GetValueOrDefault(u.Id), byType.GetValueOrDefault(ActivityType.TaskCreated),
                        credit.Submitted, credit.Approved, byType.Values.Sum()));
            })
            .OrderBy(m => m.IsCurrentMember ? 0 : 1)
            .ThenBy(m => m.Role == ProjectRole.Owner ? 0 : m.Role == ProjectRole.Lead ? 1 : 2)
            .ThenByDescending(m => m.Contribution.TotalActivity)
            .ThenBy(m => m.UserName)
            .ToList();
    }
}
