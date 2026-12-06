using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Openings;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Discovery;

public sealed record RecommendedProjectResponse(
    ProjectSummaryResponse Project,
    int Score,
    int MatchingOpeningCount,
    IReadOnlyList<CatalogRefResponse> MatchedSkills,
    bool SameUniversity,
    bool SameFaculty);

public sealed record RecommendedOpeningResponse(
    OpeningSummaryResponse Opening,
    int Score,
    int MatchedSkillCount,
    int RequiredSkillCount,
    IReadOnlyList<CatalogRefResponse> MatchedSkills,
    bool SameUniversity,
    bool SameFaculty);

/// <summary>Public candidate profile with match details. Never carries email or phone number.</summary>
public sealed record SuggestedMemberResponse(
    Guid UserId,
    string UserName,
    string FirstName,
    string LastName,
    string? PhotoUrl,
    string? Track,
    UserAvailability Availability,
    string? University,
    string? Faculty,
    int? GraduationYear,
    int Score,
    int MatchedSkillCount,
    int RequiredSkillCount,
    IReadOnlyList<CatalogRefResponse> MatchedSkills,
    bool SameUniversity,
    bool SameFaculty);

/// <summary>
/// Deterministic, non-AI matching scores shared across recommendations and suggested members.
/// Rewards both how many required skills match and how much of the opening's skill list is covered, plus campus
/// and availability bonuses.
/// </summary>
public static class MatchingScore
{
    public const int SkillMatchWeight = 20;
    public const int SkillCoverageWeight = 30;
    public const int ExtraProjectSkillWeight = 5;
    public const int MaxExtraProjectSkills = 5;
    public const int SameUniversityBonus = 15;
    public const int SameFacultyBonus = 10;
    public const int AvailableBonus = 10;

    public static int ForOpening(int matchedSkillCount, int requiredSkillCount, bool sameUniversity, bool sameFaculty)
    {
        if (matchedSkillCount <= 0 || requiredSkillCount <= 0)
            return 0;

        var matched = Math.Min(matchedSkillCount, requiredSkillCount);
        var skillScore = matched * SkillMatchWeight + (matched * SkillCoverageWeight) / requiredSkillCount;
        return skillScore + CampusBonus(sameUniversity, sameFaculty);
    }

    public static int ForProject(
        int bestOpeningMatchedCount,
        int bestOpeningRequiredCount,
        int totalDistinctMatchedSkills,
        bool sameUniversity,
        bool sameFaculty)
    {
        if (bestOpeningMatchedCount <= 0 || bestOpeningRequiredCount <= 0)
            return 0;

        var bestMatched = Math.Min(bestOpeningMatchedCount, bestOpeningRequiredCount);
        var bestScore = bestMatched * SkillMatchWeight + (bestMatched * SkillCoverageWeight) / bestOpeningRequiredCount;
        var extraSkills = Math.Clamp(totalDistinctMatchedSkills - bestMatched, 0, MaxExtraProjectSkills);
        return bestScore + extraSkills * ExtraProjectSkillWeight + CampusBonus(sameUniversity, sameFaculty);
    }

    public static int ForCandidate(
        int matchedSkillCount,
        int requiredSkillCount,
        UserAvailability availability,
        bool sameUniversity,
        bool sameFaculty)
    {
        if (matchedSkillCount <= 0 || requiredSkillCount <= 0)
            return 0;

        var matched = Math.Min(matchedSkillCount, requiredSkillCount);
        var skillScore = matched * SkillMatchWeight + (matched * SkillCoverageWeight) / requiredSkillCount;
        var availabilityBonus = availability == UserAvailability.Available ? AvailableBonus : 0;
        return skillScore + availabilityBonus + CampusBonus(sameUniversity, sameFaculty);
    }

    public static string? NormalizeCampus(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    public static (bool SameUniversity, bool SameFaculty) MatchCampus(
        string? university,
        string? faculty,
        IReadOnlySet<string> hostUniversities,
        IReadOnlySet<(string University, string Faculty)> hostFaculties)
    {
        var uni = NormalizeCampus(university);
        if (uni is null || !hostUniversities.Contains(uni))
            return (false, false);

        var fac = NormalizeCampus(faculty);
        var sameFaculty = fac is not null && hostFaculties.Contains((uni, fac));
        return (true, sameFaculty);
    }

    private static int CampusBonus(bool sameUniversity, bool sameFaculty) =>
        (sameUniversity ? SameUniversityBonus : 0) + (sameUniversity && sameFaculty ? SameFacultyBonus : 0);
}

internal sealed record HostCampusSet(
    HashSet<string> Universities,
    HashSet<(string University, string Faculty)> Faculties)
{
    public static HostCampusSet Empty => new([], []);

    public void Add(string? university, string? faculty)
    {
        var uni = MatchingScore.NormalizeCampus(university);
        if (uni is null)
            return;

        Universities.Add(uni);
        var fac = MatchingScore.NormalizeCampus(faculty);
        if (fac is not null)
            Faculties.Add((uni, fac));
    }

    public (bool SameUniversity, bool SameFaculty) Match(string? university, string? faculty) =>
        MatchingScore.MatchCampus(university, faculty, Universities, Faculties);
}

internal static class DiscoveryQueries
{
    public static async Task<(string? University, string? Faculty, HashSet<Guid> ApprovedSkillIds)> LoadCallerProfileAsync(
        this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        var profile = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => new { u.University, u.Faculty })
            .FirstOrDefaultAsync(cancellationToken);

        var skillIds = await db.UserSkills
            .Where(us => us.UserId == userId)
            .Join(db.Skills.Where(s => s.Status == SkillStatus.Approved), us => us.SkillId, s => s.Id, (us, _) => us.SkillId)
            .ToListAsync(cancellationToken);

        return (profile?.University, profile?.Faculty, skillIds.ToHashSet());
    }

    public static async Task<Dictionary<Guid, HostCampusSet>> LoadProjectCampusesAsync(
        this IApplicationDbContext db,
        IReadOnlyCollection<Guid> projectIds,
        IReadOnlyDictionary<Guid, Guid> teamOwnedProjects,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<Guid, HostCampusSet>();
        if (projectIds.Count == 0)
            return map;

        var memberCampuses = await db.ProjectMembers
            .Where(m => projectIds.Contains(m.ProjectId))
            .Join(db.Users.Where(u => u.University != null), m => m.UserId, u => u.Id, (m, u) => new { m.ProjectId, u.University, u.Faculty })
            .ToListAsync(cancellationToken);

        foreach (var row in memberCampuses)
            GetOrAdd(map, row.ProjectId).Add(row.University, row.Faculty);

        if (teamOwnedProjects.Count > 0)
        {
            var teamIds = teamOwnedProjects.Values.Distinct().ToList();
            var teamManagers = await db.TeamMembers
                .Where(tm => teamIds.Contains(tm.TeamId) && (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin))
                .Join(db.Users.Where(u => u.University != null), tm => tm.UserId, u => u.Id, (tm, u) => new { tm.TeamId, u.University, u.Faculty })
                .ToListAsync(cancellationToken);

            var byTeam = teamManagers.ToLookup(x => x.TeamId);
            foreach (var (projectId, teamId) in teamOwnedProjects)
            {
                foreach (var row in byTeam[teamId])
                    GetOrAdd(map, projectId).Add(row.University, row.Faculty);
            }
        }

        return map;
    }

    public static async Task<Dictionary<Guid, HostCampusSet>> LoadTeamCampusesAsync(
        this IApplicationDbContext db, IReadOnlyCollection<Guid> teamIds, CancellationToken cancellationToken)
    {
        var map = new Dictionary<Guid, HostCampusSet>();
        if (teamIds.Count == 0)
            return map;

        var rows = await db.TeamMembers
            .Where(m => teamIds.Contains(m.TeamId))
            .Join(db.Users.Where(u => u.University != null), m => m.UserId, u => u.Id, (m, u) => new { m.TeamId, u.University, u.Faculty })
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
            GetOrAdd(map, row.TeamId).Add(row.University, row.Faculty);

        return map;
    }

    public static async Task<Dictionary<Guid, CatalogRefResponse>> LoadSkillRefsAsync(
        this IApplicationDbContext db, IReadOnlyCollection<Guid> skillIds, CancellationToken cancellationToken)
    {
        if (skillIds.Count == 0)
            return [];

        return await db.Skills
            .Where(s => skillIds.Contains(s.Id))
            .Select(s => new CatalogRefResponse(s.Id, s.Name))
            .ToDictionaryAsync(s => s.Id, cancellationToken);
    }

    public static IReadOnlyList<CatalogRefResponse> ResolveSkills(
        IEnumerable<Guid> skillIds, IReadOnlyDictionary<Guid, CatalogRefResponse> lookup) =>
        skillIds
            .Where(lookup.ContainsKey)
            .Select(id => lookup[id])
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static HostCampusSet GetOrAdd(Dictionary<Guid, HostCampusSet> map, Guid id)
    {
        if (!map.TryGetValue(id, out var set))
        {
            set = HostCampusSet.Empty;
            map[id] = set;
        }

        return set;
    }
}
