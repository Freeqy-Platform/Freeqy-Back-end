using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Catalog;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Openings;

public sealed record OpeningUserResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

/// <summary>The caller's latest request for an opening.</summary>
public sealed record MyJoinRequestResponse(Guid Id, JoinRequestStatus Status);

/// <param name="HostName">The project's or team's name.</param>
/// <param name="MyRequest">The caller's latest request, or null when they never applied.</param>
public sealed record OpeningSummaryResponse(
    Guid Id,
    Guid? ProjectId,
    Guid? TeamId,
    string HostName,
    string Title,
    int Seats,
    int FilledSeats,
    OpeningStatus Status,
    DateTime? ClosesAt,
    IReadOnlyList<CatalogRefResponse> Skills,
    DateTime CreatedAt,
    MyJoinRequestResponse? MyRequest);

/// <param name="CanManage">The caller edits it and answers its requests.</param>
/// <param name="PendingRequestCount">Shown to managers only.</param>
/// <param name="TakesRequests">Open and before its closing date.</param>
public sealed record OpeningDetailsResponse(
    Guid Id,
    Guid? ProjectId,
    Guid? TeamId,
    string HostName,
    string Title,
    string? Description,
    int Seats,
    int FilledSeats,
    OpeningStatus Status,
    bool TakesRequests,
    DateTime? ClosesAt,
    DateTime? ClosedAt,
    IReadOnlyList<CatalogRefResponse> Skills,
    OpeningUserResponse CreatedBy,
    bool CanManage,
    int? PendingRequestCount,
    MyJoinRequestResponse? MyRequest,
    DateTime CreatedAt,
    DateTime? UpdatedAt);

public sealed record JoinRequestResponse(
    Guid Id,
    Guid OpeningId,
    string OpeningTitle,
    Guid? ProjectId,
    Guid? TeamId,
    string HostName,
    OpeningUserResponse Applicant,
    string? Message,
    JoinRequestStatus Status,
    string? RejectionReason,
    DateTime CreatedAt,
    DateTime? RespondedAt);

/// <summary>What every create/update request carries.</summary>
public interface IOpeningInput
{
    string Title { get; }
    string? Description { get; }
    int Seats { get; }
    IReadOnlyCollection<Guid> SkillIds { get; }
    DateTimeOffset? ClosesAt { get; }
}

internal static class OpeningInputs
{
    public static OpeningDetails ToDetails(this IOpeningInput input) =>
        new(input.Title, input.Description, input.Seats, input.SkillIds.Distinct().ToList(), input.ClosesAt?.UtcDateTime);
}

internal abstract class OpeningInputValidator<T> : AbstractValidator<T> where T : IOpeningInput
{
    protected OpeningInputValidator()
    {
        RuleFor(x => x.Title).NotEmpty()
            .Must(t => t.Trim().Length <= Opening.TitleMaxLength)
            .WithMessage($"Title must be 1 to {Opening.TitleMaxLength} characters.");
        RuleFor(x => x.Description).MaximumLength(Opening.DescriptionMaxLength);
        RuleFor(x => x.Seats).InclusiveBetween(Opening.MinSeats, Opening.MaxSeats);
        RuleFor(x => x.SkillIds).NotNull()
            .Must(ids => ids is not null && ids.Distinct().Count() is >= Opening.MinSkills and <= Opening.MaxSkills)
            .WithMessage($"Pick {Opening.MinSkills} to {Opening.MaxSkills} skills.")
            .Must(ids => ids is null || ids.All(id => id != Guid.Empty))
            .WithMessage("Skill ids can't be empty.");
    }
}

/// <summary>A loaded project or team with its opening scope, and what's needed to add a member to it.</summary>
internal sealed record OpeningHost(OpeningScope Scope, ProjectAccess? Project, Team? Team)
{
    public Guid? ProjectId => Project?.Project.Id;
    public Guid? TeamId => Project is null ? Team!.Id : null;

    /// <summary>
    /// People who can see the host pass (managing is checked by the opening, which returns 403). Outsiders of a
    /// private project/team get <paramref name="notFound"/>, so it never reveals that it exists.
    /// </summary>
    public Error? Guard(Guid? userId, Error notFound) => Scope.IsVisibleTo(userId) ? null : notFound;
}

internal static class OpeningQueries
{
    public static async Task<OpeningHost?> LoadProjectHostAsync(this IApplicationDbContext db, Guid projectId, Guid? userId, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId ?? Guid.Empty, cancellationToken);
        return access is null ? null : new OpeningHost(OpeningScope.ForProject(access.Project, access.Team), access, null);
    }

    public static async Task<OpeningHost?> LoadTeamHostAsync(this IApplicationDbContext db, Guid teamId, CancellationToken cancellationToken)
    {
        var team = await db.LoadTeamAsync(teamId, cancellationToken);
        return team is null ? null : new OpeningHost(OpeningScope.ForTeam(team), null, team);
    }

    /// <summary>The host of <paramref name="projectId"/> or <paramref name="teamId"/> with the error for a missing one.</summary>
    public static async Task<(OpeningHost? Host, Error NotFound)> LoadHostAsync(
        this IApplicationDbContext db, Guid? projectId, Guid? teamId, Guid? userId, CancellationToken cancellationToken) =>
        projectId is { } id
            ? (await db.LoadProjectHostAsync(id, userId, cancellationToken), ProjectErrors.NotFound)
            : (await db.LoadTeamHostAsync(teamId!.Value, cancellationToken), TeamErrors.NotFound);

    /// <summary>An opening with its skills and requests, plus its live host. Null (not found) when either is missing.</summary>
    public static async Task<(Opening Opening, OpeningHost Host)?> LoadOpeningAsync(
        this IApplicationDbContext db, Guid openingId, Guid? userId, CancellationToken cancellationToken)
    {
        var opening = await db.Openings
            .Include(o => o.Skills)
            .Include(o => o.Requests)
            .FirstOrDefaultAsync(o => o.Id == openingId, cancellationToken);
        if (opening is null)
            return null;

        var (host, _) = await db.LoadHostAsync(opening.ProjectId, opening.TeamId, userId, cancellationToken);
        return host is null ? null : (opening, host);
    }

    public static async Task<(Opening Opening, OpeningHost Host)?> LoadOpeningOfRequestAsync(
        this IApplicationDbContext db, Guid requestId, Guid userId, CancellationToken cancellationToken)
    {
        var openingId = await db.JoinRequests.Where(r => r.Id == requestId).Select(r => (Guid?)r.OpeningId).FirstOrDefaultAsync(cancellationToken);
        return openingId is null ? null : await db.LoadOpeningAsync(openingId.Value, userId, cancellationToken);
    }

    /// <summary>
    /// New skills must be approved and active catalog skills. Skills the opening already has are kept, even if an
    /// admin has since deactivated them.
    /// </summary>
    public static async Task<Error?> CheckSkillsAsync(
        this IApplicationDbContext db, OpeningDetails details, Opening? existing, CancellationToken cancellationToken)
    {
        var newSkills = details.SkillIds
            .Where(id => existing is null || existing.Skills.All(s => s.SkillId != id))
            .ToList();
        if (newSkills.Count == 0)
            return null;

        var found = await db.Skills.CountAsync(
            s => newSkills.Contains(s.Id) && s.IsActive && s.Status == SkillStatus.Approved, cancellationToken);
        return found == newSkills.Count ? null : OpeningErrors.SkillNotFound;
    }

    /// <summary>Open or Filled openings of the host (closed ones don't count toward the limit).</summary>
    public static Task<int> ActiveCountAsync(this IApplicationDbContext db, Guid? projectId, Guid? teamId, CancellationToken cancellationToken) =>
        projectId is { } id
            ? db.Openings.CountAsync(o => o.ProjectId == id && o.Status != OpeningStatus.Closed, cancellationToken)
            : db.Openings.CountAsync(o => o.TeamId == teamId && o.Status != OpeningStatus.Closed, cancellationToken);

    /// <summary>Open and before their closing date.</summary>
    public static IQueryable<Opening> TakingRequests(this IQueryable<Opening> openings, DateTime now) =>
        openings.Where(o => o.Status == OpeningStatus.Open && (o.ClosesAt == null || o.ClosesAt > now));

    /// <summary>Projects openings without changing their order.</summary>
    public static IQueryable<OpeningSummaryResponse> ProjectToSummaries(this IQueryable<Opening> openings, IApplicationDbContext db, Guid? userId) =>
        from o in openings
        select new OpeningSummaryResponse(
            o.Id,
            o.ProjectId,
            o.TeamId,
            (o.ProjectId != null
                ? db.Projects.IgnoreQueryFilters().Where(p => p.Id == o.ProjectId).Select(p => p.Name).FirstOrDefault()
                : db.Teams.IgnoreQueryFilters().Where(t => t.Id == o.TeamId).Select(t => t.Name).FirstOrDefault()) ?? string.Empty,
            o.Title,
            o.Seats,
            o.FilledSeats,
            o.Status,
            o.ClosesAt,
            (from os in o.Skills
             join s in db.Skills on os.SkillId equals s.Id
             orderby s.Name
             select new CatalogRefResponse(s.Id, s.Name)).ToList(),
            o.CreatedAt,
            userId == null
                ? null
                : o.Requests
                    .Where(r => r.ApplicantId == userId)
                    .OrderByDescending(r => r.CreatedAt)
                    .Select(r => new MyJoinRequestResponse(r.Id, r.Status))
                    .FirstOrDefault());

    /// <summary>Newest first.</summary>
    public static IQueryable<OpeningSummaryResponse> ToSummaries(this IQueryable<Opening> openings, IApplicationDbContext db, Guid? userId) =>
        openings
            .OrderByDescending(o => o.CreatedAt)
            .ThenByDescending(o => o.Id)
            .ProjectToSummaries(db, userId);

    public static async Task<OpeningDetailsResponse> ToDetailsAsync(
        this IApplicationDbContext db, Opening opening, OpeningHost host, Guid? userId, DateTime now, CancellationToken cancellationToken)
    {
        var hostName = host.Project?.Project.Name ?? host.Team!.Name;

        var skillIds = opening.Skills.Select(s => s.SkillId).ToList();
        var skills = await db.Skills
            .Where(s => skillIds.Contains(s.Id))
            .OrderBy(s => s.Name)
            .Select(s => new CatalogRefResponse(s.Id, s.Name))
            .ToListAsync(cancellationToken);

        var createdBy = await db.Users
            .Where(u => u.Id == opening.CreatedById)
            .Select(u => new OpeningUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl))
            .FirstAsync(cancellationToken);

        var canManage = userId is { } uid && host.Scope.CanManage(uid);
        var mine = userId is { } applicantId ? opening.Requests.Where(r => r.ApplicantId == applicantId).MaxBy(r => r.CreatedAt) : null;

        return new OpeningDetailsResponse(
            opening.Id,
            opening.ProjectId,
            opening.TeamId,
            hostName,
            opening.Title,
            opening.Description,
            opening.Seats,
            opening.FilledSeats,
            opening.Status,
            opening.TakesRequests(now),
            opening.ClosesAt,
            opening.ClosedAt,
            skills,
            createdBy,
            canManage,
            canManage ? opening.Requests.Count(r => r.Status == JoinRequestStatus.Pending) : null,
            mine is null ? null : new MyJoinRequestResponse(mine.Id, mine.Status),
            opening.CreatedAt,
            opening.UpdatedAt);
    }

    /// <summary>Newest first.</summary>
    public static IQueryable<JoinRequestResponse> ToResponses(this IQueryable<JoinRequest> requests, IApplicationDbContext db) =>
        from r in requests
        join o in db.Openings on r.OpeningId equals o.Id
        join u in db.Users on r.ApplicantId equals u.Id
        orderby r.CreatedAt descending, r.Id descending
        select new JoinRequestResponse(
            r.Id,
            o.Id,
            o.Title,
            o.ProjectId,
            o.TeamId,
            (o.ProjectId != null
                ? db.Projects.IgnoreQueryFilters().Where(p => p.Id == o.ProjectId).Select(p => p.Name).FirstOrDefault()
                : db.Teams.IgnoreQueryFilters().Where(t => t.Id == o.TeamId).Select(t => t.Name).FirstOrDefault()) ?? string.Empty,
            new OpeningUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl),
            r.Message,
            r.Status,
            r.RejectionReason,
            r.CreatedAt,
            r.RespondedAt);
}
