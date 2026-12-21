using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Openings;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Discovery;

/// <summary>
/// Public Planning/Active projects whose open openings match the caller's approved skills, sorted by score then newest.
/// Excludes projects the caller already belongs to, has a pending join request for, or has a pending invitation to.
/// Returns an empty list when the caller has no approved skills.
/// </summary>
public sealed record RecommendProjectsQuery(
    Guid? CategoryId = null,
    Guid? TechnologyId = null,
    bool SameUniversity = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<RecommendedProjectResponse>>;

internal sealed class RecommendProjectsQueryValidator : AbstractValidator<RecommendProjectsQuery>
{
    public RecommendProjectsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class RecommendProjectsQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    TimeProvider timeProvider)
    : IQueryHandler<RecommendProjectsQuery, PagedResponse<RecommendedProjectResponse>>
{
    public async ValueTask<Result<PagedResponse<RecommendedProjectResponse>>> Handle(
        RecommendProjectsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var (callerUniversity, callerFaculty, callerSkillIds) = await db.LoadCallerProfileAsync(userId, cancellationToken);
        if (callerSkillIds.Count == 0)
            return new PagedResponse<RecommendedProjectResponse>([], query.Page, query.PageSize, 0);

        if (query.SameUniversity && MatchingScore.NormalizeCampus(callerUniversity) is null)
            return new PagedResponse<RecommendedProjectResponse>([], query.Page, query.PageSize, 0);

        var eligibleProjects = db.Projects
            .Where(p =>
                p.Visibility == ProjectVisibility.Public && p.SuspendedAt == null &&
                (p.Status == ProjectStatus.Planning || p.Status == ProjectStatus.Active) &&
                !p.Members.Any(m => m.UserId == userId) &&
                (p.OwnerTeamId == null || !db.TeamMembers.Any(tm =>
                    tm.TeamId == p.OwnerTeamId && tm.UserId == userId &&
                    (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin))) &&
                !p.Invitations.Any(i => i.InviteeId == userId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now) &&
                !db.Openings.Any(o =>
                    o.ProjectId == p.Id &&
                    o.Requests.Any(r => r.ApplicantId == userId && r.Status == JoinRequestStatus.Pending)));

        if (query.CategoryId is { } categoryId)
            eligibleProjects = eligibleProjects.Where(p => p.CategoryId == categoryId);

        if (query.TechnologyId is { } technologyId)
            eligibleProjects = eligibleProjects.Where(p => p.Technologies.Any(t => t.TechnologyId == technologyId));

        var matchingOpenings = await (
            from o in db.Openings.TakingRequests(now)
            join p in eligibleProjects on o.ProjectId equals p.Id
            where o.Skills.Any(s => callerSkillIds.Contains(s.SkillId))
            select new
            {
                OpeningId = o.Id,
                ProjectId = p.Id,
                p.CreatedAt,
                p.OwnerTeamId,
                RequiredSkillCount = o.Skills.Count
            }).ToListAsync(cancellationToken);

        if (matchingOpenings.Count == 0)
            return new PagedResponse<RecommendedProjectResponse>([], query.Page, query.PageSize, 0);

        var openingIds = matchingOpenings.Select(o => o.OpeningId).ToList();
        var openingSkillMatches = await db.OpeningSkills
            .Where(os => openingIds.Contains(os.OpeningId) && callerSkillIds.Contains(os.SkillId))
            .Select(os => new { os.OpeningId, os.SkillId })
            .ToListAsync(cancellationToken);

        var skillsByOpening = openingSkillMatches.ToLookup(x => x.OpeningId, x => x.SkillId);

        var projectIds = matchingOpenings.Select(o => o.ProjectId).Distinct().ToList();
        var teamOwnedProjects = matchingOpenings
            .Where(o => o.OwnerTeamId.HasValue)
            .GroupBy(o => o.ProjectId)
            .ToDictionary(g => g.Key, g => g.First().OwnerTeamId!.Value);

        var campuses = MatchingScore.NormalizeCampus(callerUniversity) is not null
            ? await db.LoadProjectCampusesAsync(projectIds, teamOwnedProjects, cancellationToken)
            : [];

        var scored = new List<(Guid ProjectId, int Score, int MatchingOpeningCount, HashSet<Guid> MatchedSkillIds, bool SameUniversity, bool SameFaculty, DateTime CreatedAt)>();

        foreach (var group in matchingOpenings.GroupBy(o => o.ProjectId))
        {
            var projectId = group.Key;
            var createdAt = group.First().CreatedAt;
            var distinctMatched = new HashSet<Guid>();
            var bestScore = -1;
            var bestMatched = 0;
            var bestRequired = 1;
            var matchingOpeningCount = 0;

            foreach (var opening in group)
            {
                var matched = skillsByOpening[opening.OpeningId].ToHashSet();
                if (matched.Count == 0)
                    continue;

                matchingOpeningCount++;
                distinctMatched.UnionWith(matched);

                var openingScore = MatchingScore.ForOpening(matched.Count, opening.RequiredSkillCount, false, false);
                if (openingScore > bestScore || (openingScore == bestScore && matched.Count > bestMatched))
                {
                    bestScore = openingScore;
                    bestMatched = matched.Count;
                    bestRequired = opening.RequiredSkillCount;
                }
            }

            if (matchingOpeningCount == 0)
                continue;

            var (sameUni, sameFac) = campuses.TryGetValue(projectId, out var hostCampus)
                ? hostCampus.Match(callerUniversity, callerFaculty)
                : (false, false);

            if (query.SameUniversity && !sameUni)
                continue;

            var score = MatchingScore.ForProject(bestMatched, bestRequired, distinctMatched.Count, sameUni, sameFac);
            scored.Add((projectId, score, matchingOpeningCount, distinctMatched, sameUni, sameFac, createdAt));
        }

        if (scored.Count == 0)
            return new PagedResponse<RecommendedProjectResponse>([], query.Page, query.PageSize, 0);

        var ordered = scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.MatchedSkillIds.Count)
            .ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.ProjectId)
            .ToList();

        var total = ordered.Count;
        var page = ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToList();

        if (page.Count == 0)
            return new PagedResponse<RecommendedProjectResponse>([], query.Page, query.PageSize, total);

        var pageProjectIds = page.Select(x => x.ProjectId).ToList();
        var summaries = await db.Projects
            .Where(p => pageProjectIds.Contains(p.Id))
            .ToSummaries(db, userId)
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        var pageSkillIds = page.SelectMany(x => x.MatchedSkillIds).Distinct().ToList();
        var skillLookup = await db.LoadSkillRefsAsync(pageSkillIds, cancellationToken);

        var items = page
            .Where(x => summaries.ContainsKey(x.ProjectId))
            .Select(x => new RecommendedProjectResponse(
                summaries[x.ProjectId],
                x.Score,
                x.MatchingOpeningCount,
                DiscoveryQueries.ResolveSkills(x.MatchedSkillIds, skillLookup),
                x.SameUniversity,
                x.SameFaculty))
            .ToList();

        return new PagedResponse<RecommendedProjectResponse>(items, query.Page, query.PageSize, total);
    }
}
