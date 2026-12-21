using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Projects;

// ---------- Details ----------

/// <summary>A project with its members. Private projects are "not found" for outsiders.</summary>
public sealed record GetProjectQuery(Guid ProjectId) : IQuery<ProjectDetailsResponse>;

public sealed class GetProjectQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetProjectQuery, ProjectDetailsResponse>
{
    public async ValueTask<Result<ProjectDetailsResponse>> Handle(GetProjectQuery query, CancellationToken cancellationToken)
    {
        var summary = await db.Projects
            .Where(p => p.Id == query.ProjectId)
            .VisibleTo(db, currentUser.Id)
            .ToSummaries(db, currentUser.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (summary is null)
            return ProjectErrors.NotFound;

        var extra = await db.Projects
            .Where(p => p.Id == query.ProjectId)
            .Select(p => new { p.StartDate, p.EndDate, p.CreatedAt, p.SuspendedAt })
            .FirstAsync(cancellationToken);

        var technologies = await db.ProjectTechnologies
            .Where(pt => pt.ProjectId == query.ProjectId)
            .Join(db.Technologies, pt => pt.TechnologyId, t => t.Id, (pt, t) => t)
            .OrderBy(t => t.Name)
            .Select(t => new CatalogRefResponse(t.Id, t.Name))
            .ToListAsync(cancellationToken);

        var members = await db.MembersAsync(query.ProjectId, cancellationToken);
        var supervisors = await db.SupervisorsAsync(query.ProjectId, cancellationToken);

        return new ProjectDetailsResponse(
            summary.Id, summary.Name, summary.Description, summary.Visibility, summary.Status, summary.Owner, summary.Category,
            technologies, extra.StartDate, extra.EndDate, extra.CreatedAt, summary.MyRole, members,
            summary.Type, summary.IsSupervisor, supervisors, extra.SuspendedAt != null);
    }
}

// ---------- List ----------

/// <summary>
/// Projects the caller can see (public ones, plus private ones they belong to), filtered and paginated.
/// Search runs SQL Server Full-Text Search across project name, description and taking-requests openings.
/// With <paramref name="Mine"/>: only projects the caller is in or manages through their team.
/// </summary>
public sealed record ListProjectsQuery(
    string? Search = null,
    ProjectStatus? Status = null,
    Guid? CategoryId = null,
    Guid? TechnologyId = null,
    Guid[]? TechnologyIds = null,
    Guid[]? SkillIds = null,
    string? University = null,
    bool HasOpenings = false,
    Guid? TeamId = null,
    Guid? OwnerUserId = null,
    bool Mine = false,
    SearchSort? Sort = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize,
    ProjectType? Type = null) : IQuery<PagedResponse<ProjectSummaryResponse>>;

internal sealed class ListProjectsQueryValidator : AbstractValidator<ListProjectsQuery>
{
    public ListProjectsQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(Project.NameMaxLength);
        RuleFor(x => x.Status).IsInEnum();
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.Sort).IsInEnum();
        RuleFor(x => x.University).MaximumLength(200);
        RuleFor(x => x.TechnologyIds)
            .Must(ids => ids is null || (ids.Length <= 20 && ids.All(id => id != Guid.Empty)))
            .WithMessage("Pick up to 20 non-empty technology ids.");
        RuleFor(x => x.SkillIds)
            .Must(ids => ids is null || (ids.Length <= 20 && ids.All(id => id != Guid.Empty)))
            .WithMessage("Pick up to 20 non-empty skill ids.");
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListProjectsQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFullTextSearch fullTextSearch,
    TimeProvider timeProvider)
    : IQueryHandler<ListProjectsQuery, PagedResponse<ProjectSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<ProjectSummaryResponse>>> Handle(ListProjectsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var projects = query.Mine && userId is not null
            ? db.Projects.AccessibleTo(db, userId.Value)
            : db.Projects.VisibleTo(db, userId);

        if (query.Status is { } status)
            projects = projects.Where(p => p.Status == status);

        if (query.Type is { } type)
            projects = projects.Where(p => p.Type == type);

        if (query.CategoryId is { } categoryId)
            projects = projects.Where(p => p.CategoryId == categoryId);

        var technologyIds = CollectIds(query.TechnologyId, query.TechnologyIds);
        if (technologyIds.Count > 0)
            projects = projects.Where(p => p.Technologies.Any(t => technologyIds.Contains(t.TechnologyId)));

        var skillIds = CollectIds(null, query.SkillIds);
        if (skillIds.Count > 0)
        {
            projects = projects.Where(p =>
                p.Status != ProjectStatus.Archived &&
                db.Openings.Any(o =>
                    o.ProjectId == p.Id &&
                    o.Status == OpeningStatus.Open &&
                    (o.ClosesAt == null || o.ClosesAt > now) &&
                    o.Skills.Any(s => skillIds.Contains(s.SkillId))));
        }

        if (query.HasOpenings)
        {
            projects = projects.Where(p =>
                p.Status != ProjectStatus.Archived &&
                db.Openings.Any(o =>
                    o.ProjectId == p.Id &&
                    o.Status == OpeningStatus.Open &&
                    (o.ClosesAt == null || o.ClosesAt > now)));
        }

        if (!string.IsNullOrWhiteSpace(query.University))
        {
            var university = query.University.Trim();
            projects = projects.Where(p =>
                p.Members.Any(m => db.Users.Any(u => u.Id == m.UserId && u.University != null && u.University.Contains(university))) ||
                (p.OwnerTeamId != null && db.TeamMembers.Any(tm =>
                    tm.TeamId == p.OwnerTeamId &&
                    (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin) &&
                    db.Users.Any(u => u.Id == tm.UserId && u.University != null && u.University.Contains(university)))));
        }

        if (query.TeamId is { } teamId)
            projects = projects.Where(p => p.OwnerTeamId == teamId);

        if (query.OwnerUserId is { } ownerUserId)
            projects = projects.Where(p => p.OwnerUserId == ownerUserId);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            if (FullTextQuery.BuildContainsCondition(query.Search) is null)
                return new PagedResponse<ProjectSummaryResponse>([], query.Page, query.PageSize, 0);

            var ranked = projects.Join(
                fullTextSearch.SearchProjects(query.Search, now),
                p => p.Id,
                h => h.Id,
                (p, h) => new { Project = p, h.Rank });

            var total = await ranked.CountAsync(cancellationToken);
            if (total == 0)
                return new PagedResponse<ProjectSummaryResponse>([], query.Page, query.PageSize, 0);

            var sort = query.Sort ?? SearchSort.Relevant;
            var ordered = sort == SearchSort.Newest
                ? ranked.OrderByDescending(x => x.Project.CreatedAt).ThenByDescending(x => x.Project.Id)
                : ranked.OrderByDescending(x => x.Rank).ThenByDescending(x => x.Project.CreatedAt).ThenByDescending(x => x.Project.Id);

            var pageIds = await ordered
                .Skip((query.Page - 1) * query.PageSize)
                .Take(query.PageSize)
                .Select(x => x.Project.Id)
                .ToListAsync(cancellationToken);

            var summaries = await db.Projects
                .Where(p => pageIds.Contains(p.Id))
                .ToSummaries(db, userId)
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            var items = pageIds.Where(summaries.ContainsKey).Select(id => summaries[id]).ToList();
            return new PagedResponse<ProjectSummaryResponse>(items, query.Page, query.PageSize, total);
        }

        return await projects
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            .ToSummaries(db, userId)
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }

    private static List<Guid> CollectIds(Guid? single, Guid[]? many)
    {
        var ids = new List<Guid>();
        if (single is { } s)
            ids.Add(s);
        if (many is not null)
            ids.AddRange(many);
        return ids.Distinct().ToList();
    }
}
