using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Openings;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Discovery;

/// <summary>
/// Openings taking requests across public Planning/Active projects and public teams that match the caller's approved
/// skills, sorted by score then newest. Excludes hosts the caller belongs to, has a pending invitation to, or openings
/// they already have a pending join request for.
/// </summary>
public sealed record RecommendOpeningsQuery(
    OpeningHostType? HostType = null,
    Guid? CategoryId = null,
    bool SameUniversity = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<RecommendedOpeningResponse>>;

internal sealed class RecommendOpeningsQueryValidator : AbstractValidator<RecommendOpeningsQuery>
{
    public RecommendOpeningsQueryValidator()
    {
        RuleFor(x => x.HostType).IsInEnum();
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class RecommendOpeningsQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    TimeProvider timeProvider)
    : IQueryHandler<RecommendOpeningsQuery, PagedResponse<RecommendedOpeningResponse>>
{
    public async ValueTask<Result<PagedResponse<RecommendedOpeningResponse>>> Handle(
        RecommendOpeningsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var (callerUniversity, callerFaculty, callerSkillIds) = await db.LoadCallerProfileAsync(userId, cancellationToken);
        if (callerSkillIds.Count == 0)
            return new PagedResponse<RecommendedOpeningResponse>([], query.Page, query.PageSize, 0);

        if (query.SameUniversity && MatchingScore.NormalizeCampus(callerUniversity) is null)
            return new PagedResponse<RecommendedOpeningResponse>([], query.Page, query.PageSize, 0);

        var openings = db.Openings
            .TakingRequests(now)
            .Where(o =>
                !o.Requests.Any(r => r.ApplicantId == userId && r.Status == JoinRequestStatus.Pending) &&
                o.Skills.Any(s => callerSkillIds.Contains(s.SkillId)) &&
                (
                    (o.ProjectId != null && db.Projects.Any(p =>
                        p.Id == o.ProjectId &&
                        p.Visibility == ProjectVisibility.Public && p.SuspendedAt == null &&
                        (p.Status == ProjectStatus.Planning || p.Status == ProjectStatus.Active) &&
                        !p.Members.Any(m => m.UserId == userId) &&
                        (p.OwnerTeamId == null || !db.TeamMembers.Any(tm =>
                            tm.TeamId == p.OwnerTeamId && tm.UserId == userId &&
                            (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin))) &&
                        !p.Invitations.Any(i => i.InviteeId == userId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now))) ||
                    (o.TeamId != null && db.Teams.Any(t =>
                        t.Id == o.TeamId &&
                        t.Visibility == TeamVisibility.Public && t.SuspendedAt == null &&
                        !t.Members.Any(m => m.UserId == userId) &&
                        !t.Invitations.Any(i => i.InviteeId == userId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)))
                ));

        openings = query.HostType switch
        {
            OpeningHostType.Project => openings.Where(o => o.ProjectId != null),
            OpeningHostType.Team => openings.Where(o => o.TeamId != null),
            _ => openings
        };

        if (query.CategoryId is { } categoryId)
            openings = openings.Where(o => o.ProjectId != null && db.Projects.Any(p => p.Id == o.ProjectId && p.CategoryId == categoryId));

        var candidates = await openings
            .Select(o => new
            {
                o.Id,
                o.ProjectId,
                o.TeamId,
                o.CreatedAt,
                RequiredSkillCount = o.Skills.Count,
                OwnerTeamId = o.ProjectId != null
                    ? db.Projects.Where(p => p.Id == o.ProjectId).Select(p => p.OwnerTeamId).FirstOrDefault()
                    : null
            })
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
            return new PagedResponse<RecommendedOpeningResponse>([], query.Page, query.PageSize, 0);

        var openingIds = candidates.Select(c => c.Id).ToList();
        var openingSkillMatches = await db.OpeningSkills
            .Where(os => openingIds.Contains(os.OpeningId) && callerSkillIds.Contains(os.SkillId))
            .Select(os => new { os.OpeningId, os.SkillId })
            .ToListAsync(cancellationToken);

        var skillsByOpening = openingSkillMatches.ToLookup(x => x.OpeningId, x => x.SkillId);

        Dictionary<Guid, HostCampusSet> projectCampuses = [];
        Dictionary<Guid, HostCampusSet> teamCampuses = [];
        if (MatchingScore.NormalizeCampus(callerUniversity) is not null)
        {
            var projectIds = candidates.Where(c => c.ProjectId.HasValue).Select(c => c.ProjectId!.Value).Distinct().ToList();
            var teamOwnedProjects = candidates
                .Where(c => c.ProjectId.HasValue && c.OwnerTeamId.HasValue)
                .GroupBy(c => c.ProjectId!.Value)
                .ToDictionary(g => g.Key, g => g.First().OwnerTeamId!.Value);
            var teamIds = candidates.Where(c => c.TeamId.HasValue).Select(c => c.TeamId!.Value).Distinct().ToList();

            projectCampuses = await db.LoadProjectCampusesAsync(projectIds, teamOwnedProjects, cancellationToken);
            teamCampuses = await db.LoadTeamCampusesAsync(teamIds, cancellationToken);
        }

        var scored = new List<(Guid OpeningId, int Score, int RequiredSkillCount, HashSet<Guid> MatchedSkillIds, bool SameUniversity, bool SameFaculty, DateTime CreatedAt)>();

        foreach (var candidate in candidates)
        {
            var matched = skillsByOpening[candidate.Id].ToHashSet();
            if (matched.Count == 0)
                continue;

            HostCampusSet? campus = null;
            if (candidate.ProjectId is { } projectId)
                projectCampuses.TryGetValue(projectId, out campus);
            else if (candidate.TeamId is { } teamId)
                teamCampuses.TryGetValue(teamId, out campus);

            var (sameUni, sameFac) = campus is not null
                ? campus.Match(callerUniversity, callerFaculty)
                : (false, false);

            if (query.SameUniversity && !sameUni)
                continue;

            var score = MatchingScore.ForOpening(matched.Count, candidate.RequiredSkillCount, sameUni, sameFac);
            scored.Add((candidate.Id, score, candidate.RequiredSkillCount, matched, sameUni, sameFac, candidate.CreatedAt));
        }

        if (scored.Count == 0)
            return new PagedResponse<RecommendedOpeningResponse>([], query.Page, query.PageSize, 0);

        var ordered = scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.MatchedSkillIds.Count)
            .ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.OpeningId)
            .ToList();

        var total = ordered.Count;
        var page = ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToList();

        if (page.Count == 0)
            return new PagedResponse<RecommendedOpeningResponse>([], query.Page, query.PageSize, total);

        var pageOpeningIds = page.Select(x => x.OpeningId).ToList();
        var summaries = await db.Openings
            .Where(o => pageOpeningIds.Contains(o.Id))
            .ProjectToSummaries(db, userId)
            .ToDictionaryAsync(o => o.Id, cancellationToken);

        var pageSkillIds = page.SelectMany(x => x.MatchedSkillIds).Distinct().ToList();
        var skillLookup = await db.LoadSkillRefsAsync(pageSkillIds, cancellationToken);

        var items = page
            .Where(x => summaries.ContainsKey(x.OpeningId))
            .Select(x => new RecommendedOpeningResponse(
                summaries[x.OpeningId],
                x.Score,
                x.MatchedSkillIds.Count,
                x.RequiredSkillCount,
                DiscoveryQueries.ResolveSkills(x.MatchedSkillIds, skillLookup),
                x.SameUniversity,
                x.SameFaculty))
            .ToList();

        return new PagedResponse<RecommendedOpeningResponse>(items, query.Page, query.PageSize, total);
    }
}
