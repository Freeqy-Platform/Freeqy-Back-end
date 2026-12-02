using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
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
            .Select(p => new { p.StartDate, p.EndDate, p.CreatedAt })
            .FirstAsync(cancellationToken);

        var technologies = await db.ProjectTechnologies
            .Where(pt => pt.ProjectId == query.ProjectId)
            .Join(db.Technologies, pt => pt.TechnologyId, t => t.Id, (pt, t) => t)
            .OrderBy(t => t.Name)
            .Select(t => new CatalogRefResponse(t.Id, t.Name))
            .ToListAsync(cancellationToken);

        var members = await db.MembersAsync(query.ProjectId, cancellationToken);

        return new ProjectDetailsResponse(
            summary.Id, summary.Name, summary.Description, summary.Visibility, summary.Status, summary.Owner, summary.Category,
            technologies, extra.StartDate, extra.EndDate, extra.CreatedAt, summary.MyRole, members);
    }
}

// ---------- List ----------

/// <summary>
/// Projects the caller can see (public ones, plus private ones they belong to), filtered and paginated.
/// With <paramref name="Mine"/>: only projects the caller is in or manages through their team.
/// </summary>
public sealed record ListProjectsQuery(
    string? Search = null,
    ProjectStatus? Status = null,
    Guid? CategoryId = null,
    Guid? TechnologyId = null,
    Guid? TeamId = null,
    Guid? OwnerUserId = null,
    bool Mine = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<ProjectSummaryResponse>>;

internal sealed class ListProjectsQueryValidator : AbstractValidator<ListProjectsQuery>
{
    public ListProjectsQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(Project.NameMaxLength);
        RuleFor(x => x.Status).IsInEnum();
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class ListProjectsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListProjectsQuery, PagedResponse<ProjectSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<ProjectSummaryResponse>>> Handle(ListProjectsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id;
        var projects = query.Mine && userId is not null
            ? db.Projects.AccessibleTo(db, userId.Value)
            : db.Projects.VisibleTo(db, userId);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = Project.Normalize(query.Search);
            projects = projects.Where(p => p.NormalizedName.Contains(search));
        }

        if (query.Status is { } status)
            projects = projects.Where(p => p.Status == status);

        if (query.CategoryId is { } categoryId)
            projects = projects.Where(p => p.CategoryId == categoryId);

        if (query.TechnologyId is { } technologyId)
            projects = projects.Where(p => p.Technologies.Any(t => t.TechnologyId == technologyId));

        if (query.TeamId is { } teamId)
            projects = projects.Where(p => p.OwnerTeamId == teamId);

        if (query.OwnerUserId is { } ownerUserId)
            projects = projects.Where(p => p.OwnerUserId == ownerUserId);

        return await projects
            .OrderByDescending(p => p.CreatedAt)
            .ToSummaries(db, userId)
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
