using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Application.Features.Openings;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Discovery;

/// <summary>
/// Candidate users whose approved skills match the required skills of an opening, or of all taking-requests openings
/// of a project or team. Managers only (private hosts return 404 to outsiders; non-managers get 403).
/// Excludes existing members, users with a pending join request or pending invitation on the host, blocked/unconfirmed
/// accounts, users the caller blocked or was blocked by, and users marked <see cref="UserAvailability.NotLookingForProjects"/>.
/// </summary>
public sealed record SuggestMembersQuery(
    Guid? OpeningId = null,
    Guid? ProjectId = null,
    Guid? TeamId = null,
    bool SameUniversity = false,
    bool SameFaculty = false,
    string? University = null,
    string? Faculty = null,
    UserAvailability? Availability = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<SuggestedMemberResponse>>;

internal sealed class SuggestMembersQueryValidator : AbstractValidator<SuggestMembersQuery>
{
    public SuggestMembersQueryValidator()
    {
        RuleFor(x => x)
            .Must(x => (x.OpeningId.HasValue ? 1 : 0) + (x.ProjectId.HasValue ? 1 : 0) + (x.TeamId.HasValue ? 1 : 0) == 1)
            .WithMessage("Specify exactly one of openingId, projectId or teamId.")
            .OverridePropertyName("Target");
        RuleFor(x => x.University).MaximumLength(200);
        RuleFor(x => x.Faculty).MaximumLength(200);
        RuleFor(x => x.Availability).IsInEnum();
        this.ValidPaging(x => x.Page, x => x.PageSize);
    }
}

public sealed class SuggestMembersQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    TimeProvider timeProvider)
    : IQueryHandler<SuggestMembersQuery, PagedResponse<SuggestedMemberResponse>>
{
    public async ValueTask<Result<PagedResponse<SuggestedMemberResponse>>> Handle(
        SuggestMembersQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        OpeningHost host;
        List<Guid> requiredSkillIds;

        if (query.OpeningId is { } openingId)
        {
            if (await db.LoadOpeningAsync(openingId, userId, cancellationToken) is not ({ } opening, { } loadedHost))
                return OpeningErrors.NotFound;

            if (loadedHost.Guard(userId, OpeningErrors.NotFound) is { } denied)
                return denied;

            if (!loadedHost.Scope.CanManage(userId))
                return OpeningErrors.NotAllowed;

            if (loadedHost.Scope.HostBlocker is not null || !opening.TakesRequests(now))
                return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, 0);

            host = loadedHost;
            requiredSkillIds = opening.Skills.Select(s => s.SkillId).Distinct().ToList();
        }
        else
        {
            var (loadedHost, notFound) = await db.LoadHostAsync(query.ProjectId, query.TeamId, userId, cancellationToken);
            if (loadedHost is null)
                return notFound;

            if (loadedHost.Guard(userId, notFound) is { } denied)
                return denied;

            if (!loadedHost.Scope.CanManage(userId))
                return OpeningErrors.NotAllowed;

            if (loadedHost.Scope.HostBlocker is not null)
                return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, 0);

            host = loadedHost;
            var hostOpenings = host.ProjectId is { } pid
                ? db.Openings.Where(o => o.ProjectId == pid)
                : db.Openings.Where(o => o.TeamId == host.TeamId);

            requiredSkillIds = await hostOpenings
                .TakingRequests(now)
                .SelectMany(o => o.Skills.Select(s => s.SkillId))
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        if (requiredSkillIds.Count == 0 || query.Availability == UserAvailability.NotLookingForProjects)
            return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, 0);

        // Excluded users: current members (incl. owning team managers), pending join requests on the host, pending invitations
        var excludedIds = host.Scope.Members.ToHashSet();

        var hostOpeningsForPending = host.ProjectId is { } projectId
            ? db.Openings.Where(o => o.ProjectId == projectId)
            : db.Openings.Where(o => o.TeamId == host.TeamId);

        var pendingApplicants = await hostOpeningsForPending
            .SelectMany(o => o.Requests.Where(r => r.Status == JoinRequestStatus.Pending).Select(r => r.ApplicantId))
            .Distinct()
            .ToListAsync(cancellationToken);
        excludedIds.UnionWith(pendingApplicants);

        var pendingInvitees = host.ProjectId is { } projId
            ? await db.ProjectInvitations
                .Where(i => i.ProjectId == projId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
                .Select(i => i.InviteeId)
                .ToListAsync(cancellationToken)
            : await db.TeamInvitations
                .Where(i => i.TeamId == host.TeamId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
                .Select(i => i.InviteeId)
                .ToListAsync(cancellationToken);
        excludedIds.UnionWith(pendingInvitees);

        // Host campus set from all current members (which includes the calling manager)
        var hostMemberIds = host.Scope.Members.ToList();
        var hostCampusRows = await db.Users
            .Where(u => hostMemberIds.Contains(u.Id) && u.University != null)
            .Select(u => new { u.University, u.Faculty })
            .ToListAsync(cancellationToken);

        var hostCampus = HostCampusSet.Empty;
        foreach (var row in hostCampusRows)
            hostCampus.Add(row.University, row.Faculty);

        if ((query.SameUniversity && hostCampus.Universities.Count == 0) ||
            (query.SameFaculty && hostCampus.Faculties.Count == 0))
            return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, 0);

        var blockedWithCaller = db.BlockedWith(userId);
        var candidatesQuery = db.Users
            .Where(u =>
                !blockedWithCaller.Contains(u.Id) &&
                u.EmailConfirmed &&
                u.BlockedAt == null &&
                u.Availability != UserAvailability.NotLookingForProjects &&
                !excludedIds.Contains(u.Id) &&
                db.UserSkills.Any(us =>
                    us.UserId == u.Id &&
                    requiredSkillIds.Contains(us.SkillId) &&
                    db.Skills.Any(s => s.Id == us.SkillId && s.Status == SkillStatus.Approved)));

        if (query.Availability is { } availability)
            candidatesQuery = candidatesQuery.Where(u => u.Availability == availability);

        if (!string.IsNullOrWhiteSpace(query.University))
        {
            var university = query.University.Trim();
            candidatesQuery = candidatesQuery.Where(u => u.University != null && u.University.Contains(university));
        }

        if (!string.IsNullOrWhiteSpace(query.Faculty))
        {
            var faculty = query.Faculty.Trim();
            candidatesQuery = candidatesQuery.Where(u => u.Faculty != null && u.Faculty.Contains(faculty));
        }

        var candidates = await candidatesQuery
            .Select(u => new { u.Id, u.Availability, u.University, u.Faculty, u.CreatedAt })
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
            return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, 0);

        var candidateIds = candidates.Select(c => c.Id).ToList();
        var matchedPairs = await db.UserSkills
            .Where(us => candidateIds.Contains(us.UserId) && requiredSkillIds.Contains(us.SkillId))
            .Join(db.Skills.Where(s => s.Status == SkillStatus.Approved), us => us.SkillId, s => s.Id, (us, _) => new { us.UserId, us.SkillId })
            .ToListAsync(cancellationToken);

        var skillsByUser = matchedPairs.ToLookup(x => x.UserId, x => x.SkillId);

        var scored = new List<(Guid UserId, int Score, HashSet<Guid> MatchedSkillIds, UserAvailability Availability, bool SameUniversity, bool SameFaculty, DateTime CreatedAt)>();
        foreach (var candidate in candidates)
        {
            var matched = skillsByUser[candidate.Id].ToHashSet();
            if (matched.Count == 0)
                continue;

            var (sameUni, sameFac) = hostCampus.Match(candidate.University, candidate.Faculty);
            if (query.SameUniversity && !sameUni)
                continue;
            if (query.SameFaculty && !sameFac)
                continue;

            var score = MatchingScore.ForCandidate(matched.Count, requiredSkillIds.Count, candidate.Availability, sameUni, sameFac);
            scored.Add((candidate.Id, score, matched, candidate.Availability, sameUni, sameFac, candidate.CreatedAt));
        }

        if (scored.Count == 0)
            return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, 0);

        var ordered = scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.MatchedSkillIds.Count)
            .ThenBy(x => x.Availability)
            .ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.UserId)
            .ToList();

        var total = ordered.Count;
        var page = ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToList();

        if (page.Count == 0)
            return new PagedResponse<SuggestedMemberResponse>([], query.Page, query.PageSize, total);

        var pageUserIds = page.Select(x => x.UserId).ToList();
        var profiles = await db.Users
            .Where(u => pageUserIds.Contains(u.Id))
            .Select(u => new
            {
                u.Id,
                UserName = u.UserName!,
                u.FirstName,
                u.LastName,
                u.PhotoUrl,
                Track = db.Tracks.Where(t => t.Id == u.TrackId).Select(t => t.Name).FirstOrDefault(),
                u.Availability,
                u.University,
                u.Faculty,
                u.GraduationYear
            })
            .ToDictionaryAsync(u => u.Id, cancellationToken);

        var pageSkillIds = page.SelectMany(x => x.MatchedSkillIds).Distinct().ToList();
        var skillLookup = await db.LoadSkillRefsAsync(pageSkillIds, cancellationToken);

        var items = page
            .Where(x => profiles.ContainsKey(x.UserId))
            .Select(x =>
            {
                var p = profiles[x.UserId];
                return new SuggestedMemberResponse(
                    p.Id,
                    p.UserName,
                    p.FirstName,
                    p.LastName,
                    p.PhotoUrl,
                    p.Track,
                    p.Availability,
                    p.University,
                    p.Faculty,
                    p.GraduationYear,
                    x.Score,
                    x.MatchedSkillIds.Count,
                    requiredSkillIds.Count,
                    DiscoveryQueries.ResolveSkills(x.MatchedSkillIds, skillLookup),
                    x.SameUniversity,
                    x.SameFaculty);
            })
            .ToList();

        return new PagedResponse<SuggestedMemberResponse>(items, query.Page, query.PageSize, total);
    }
}
