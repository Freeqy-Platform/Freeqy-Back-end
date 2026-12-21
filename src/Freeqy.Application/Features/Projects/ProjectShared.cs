using System.Linq.Expressions;
using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Projects;

/// <param name="Name">The owner's user name, or the team's name.</param>
public sealed record ProjectOwnerResponse(ProjectOwnerType Type, Guid Id, string Name);

public sealed record CatalogRefResponse(Guid Id, string Name);

/// <param name="MyRole">The caller's effective role (team Owner/Admins count as Owner), or null.</param>
public sealed record ProjectSummaryResponse(
    Guid Id,
    string Name,
    string? Description,
    ProjectVisibility Visibility,
    ProjectStatus Status,
    ProjectOwnerResponse Owner,
    CatalogRefResponse Category,
    int MemberCount,
    ProjectRole? MyRole,
    ProjectType Type = ProjectType.Personal,
    bool IsSupervisor = false);

public sealed record ProjectMemberResponse(
    Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, ProjectRole Role, DateTime JoinedAt);

public sealed record ProjectDetailsResponse(
    Guid Id,
    string Name,
    string? Description,
    ProjectVisibility Visibility,
    ProjectStatus Status,
    ProjectOwnerResponse Owner,
    CatalogRefResponse Category,
    IReadOnlyList<CatalogRefResponse> Technologies,
    DateOnly? StartDate,
    DateOnly? EndDate,
    DateTime CreatedAt,
    ProjectRole? MyRole,
    IReadOnlyList<ProjectMemberResponse> Members,
    ProjectType Type,
    bool IsSupervisor,
    IReadOnlyList<ProjectSupervisorResponse> Supervisors,
    bool IsSuspended = false);

/// <summary>A project's supervisor. No email or phone, like every public profile.</summary>
public sealed record ProjectSupervisorResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, DateTime JoinedAt);

public sealed record ProjectInvitationResponse(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    Guid InviteeId,
    string InviteeUserName,
    Guid InvitedById,
    string InvitedByUserName,
    ProjectRole Role,
    InvitationStatus Status,
    DateTime CreatedAt,
    DateTime ExpiresAt);

/// <summary>A loaded project with the owning team (when there is one) and the caller's rights in it.</summary>
internal sealed record ProjectAccess(Project Project, Team? Team, ProjectActor Actor);

internal static class ProjectQueries
{
    /// <summary>
    /// Loads a live project (members, technologies and the invitations matching <paramref name="invitations"/>),
    /// its owning team, and what <paramref name="userId"/> may do in it. Null when the project doesn't exist.
    /// </summary>
    public static async Task<ProjectAccess?> LoadProjectAsync(
        this IApplicationDbContext db,
        Guid projectId,
        Guid userId,
        CancellationToken cancellationToken,
        Expression<Func<ProjectInvitation, bool>>? invitations = null)
    {
        var project = await db.Projects
            .Include(p => p.Members)
            .Include(p => p.Technologies)
            .Include(p => p.Supervisors)
            .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null)
            return null;

        // Tracked invitations are attached to project.Invitations by EF's relationship fix-up
        if (invitations is not null)
            await db.ProjectInvitations.Where(i => i.ProjectId == projectId).Where(invitations).LoadAsync(cancellationToken);

        Team? team = null;
        if (project.OwnerTeamId is { } teamId)
        {
            team = await db.LoadTeamAsync(teamId, cancellationToken);
            if (team is null)
                return null; // Teams with live projects can't be deleted, so this only guards against bad data
        }

        return new ProjectAccess(project, team, project.ActorFor(userId, team));
    }

    /// <summary>Live projects owned by the user or team.</summary>
    public static Task<int> OwnedProjectCountAsync(
        this IApplicationDbContext db, ProjectOwnerType ownerType, Guid ownerId, CancellationToken cancellationToken) =>
        ownerType == ProjectOwnerType.User
            ? db.Projects.CountAsync(p => p.OwnerUserId == ownerId, cancellationToken)
            : db.Projects.CountAsync(p => p.OwnerTeamId == ownerId, cancellationToken);

    /// <summary>
    /// New catalog references must point at active items. References the project already has are kept,
    /// even if an admin has since deactivated them.
    /// </summary>
    public static async Task<Error?> CheckCatalogAsync(
        this IApplicationDbContext db, ProjectDetails details, Project? existing, CancellationToken cancellationToken)
    {
        if (existing?.CategoryId != details.CategoryId &&
            !await db.Categories.AnyAsync(c => c.Id == details.CategoryId && c.IsActive, cancellationToken))
            return ProjectErrors.CategoryNotFound;

        var newTechnologies = details.TechnologyIds
            .Distinct()
            .Where(id => existing is null || existing.Technologies.All(t => t.TechnologyId != id))
            .ToList();
        if (newTechnologies.Count > 0 &&
            await db.Technologies.CountAsync(t => newTechnologies.Contains(t.Id) && t.IsActive, cancellationToken) != newTechnologies.Count)
            return ProjectErrors.TechnologyNotFound;

        return null;
    }

    /// <summary>Projects the user can see: public ones, plus private ones they are in or manage through the team.</summary>
    public static IQueryable<Project> VisibleTo(this IQueryable<Project> projects, IApplicationDbContext db, Guid? userId) =>
        projects.Where(p =>
            p.Visibility == ProjectVisibility.Public && p.SuspendedAt == null ||
            userId != null && (
                p.Members.Any(m => m.UserId == userId) ||
                p.Supervisors.Any(s => s.UserId == userId) ||
                db.TeamMembers.Any(tm => tm.TeamId == p.OwnerTeamId && tm.UserId == userId &&
                                         (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin))));

    /// <summary>Projects the user is a member of, or whose owning team they manage.</summary>
    public static IQueryable<Project> AccessibleTo(this IQueryable<Project> projects, IApplicationDbContext db, Guid userId) =>
        projects.Where(p =>
            p.Members.Any(m => m.UserId == userId) ||
            db.TeamMembers.Any(tm => tm.TeamId == p.OwnerTeamId && tm.UserId == userId &&
                                     (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin)));

    public static IQueryable<ProjectSummaryResponse> ToSummaries(this IQueryable<Project> projects, IApplicationDbContext db, Guid? userId) =>
        projects.Select(p => new ProjectSummaryResponse(
            p.Id,
            p.Name,
            p.Description,
            p.Visibility,
            p.Status,
            new ProjectOwnerResponse(
                p.OwnerType,
                p.OwnerType == ProjectOwnerType.User ? p.OwnerUserId!.Value : p.OwnerTeamId!.Value,
                (p.OwnerType == ProjectOwnerType.User
                    ? db.Users.Where(u => u.Id == p.OwnerUserId).Select(u => u.UserName).FirstOrDefault()
                    : db.Teams.Where(t => t.Id == p.OwnerTeamId).Select(t => t.Name).FirstOrDefault()) ?? string.Empty),
            new CatalogRefResponse(
                p.CategoryId,
                db.Categories.Where(c => c.Id == p.CategoryId).Select(c => c.Name).FirstOrDefault() ?? string.Empty),
            p.Members.Count,
            db.TeamMembers.Any(tm => tm.TeamId == p.OwnerTeamId && tm.UserId == userId &&
                                     (tm.Role == TeamRole.Owner || tm.Role == TeamRole.Admin))
                ? ProjectRole.Owner
                : p.Members.Where(m => m.UserId == userId).Select(m => (ProjectRole?)m.Role).FirstOrDefault(),
            p.Type,
            p.Supervisors.Any(s => s.UserId == userId)));

    public static async Task<IReadOnlyList<ProjectMemberResponse>> MembersAsync(
        this IApplicationDbContext db, Guid projectId, CancellationToken cancellationToken) =>
        await db.ProjectMembers
            .Where(m => m.ProjectId == projectId)
            .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { m, u })
            // Roles are stored as text, so rank them explicitly: Owner, Leads, then Members
            .OrderBy(x => x.m.Role == ProjectRole.Owner ? 0 : x.m.Role == ProjectRole.Lead ? 1 : 2)
            .ThenBy(x => x.m.JoinedAt)
            .Select(x => new ProjectMemberResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl, x.m.Role, x.m.JoinedAt))
            .ToListAsync(cancellationToken);

    public static async Task<IReadOnlyList<ProjectSupervisorResponse>> SupervisorsAsync(
        this IApplicationDbContext db, Guid projectId, CancellationToken cancellationToken) =>
        await db.ProjectSupervisors
            .Where(s => s.ProjectId == projectId)
            .Join(db.Users, s => s.UserId, u => u.Id, (s, u) => new { s, u })
            .OrderBy(x => x.s.JoinedAt)
            .Select(x => new ProjectSupervisorResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl, x.s.JoinedAt))
            .ToListAsync(cancellationToken);

    /// <summary>Invitations as the API shows them, with project and user names filled in.</summary>
    public static IQueryable<ProjectInvitationResponse> ToResponses(this IQueryable<ProjectInvitation> invitations, IApplicationDbContext db) =>
        from i in invitations
        join p in db.Projects on i.ProjectId equals p.Id
        join invitee in db.Users on i.InviteeId equals invitee.Id
        join inviter in db.Users on i.InvitedById equals inviter.Id
        orderby i.CreatedAt descending
        select new ProjectInvitationResponse(
            i.Id, p.Id, p.Name, invitee.Id, invitee.UserName!, inviter.Id, inviter.UserName!,
            i.Role, i.Status, i.CreatedAt, i.ExpiresAt);
}

internal static class ProjectRules
{
    public static void ProjectDetails<T>(this AbstractValidator<T> validator, Func<T, ProjectDetails> details)
    {
        validator.RuleFor(x => details(x).Name).NotEmpty()
            .Must(n => Project.Normalize(n).Length is > 0 and <= Project.NameMaxLength)
            .WithMessage($"Name must be 1 to {Project.NameMaxLength} characters.")
            .OverridePropertyName("Name");
        validator.RuleFor(x => details(x).Description).MaximumLength(Project.DescriptionMaxLength).OverridePropertyName("Description");
        validator.RuleFor(x => details(x).Visibility).IsInEnum().OverridePropertyName("Visibility");
        validator.RuleFor(x => details(x).Type).IsInEnum().OverridePropertyName("Type");
        validator.RuleFor(x => details(x).CategoryId).NotEmpty().OverridePropertyName("CategoryId");
        validator.RuleFor(x => details(x).TechnologyIds)
            .Must(ids => ids.Count <= Project.MaxTechnologies)
            .WithMessage($"A project can list at most {Project.MaxTechnologies} technologies.")
            .OverridePropertyName("TechnologyIds");
        validator.RuleFor(x => details(x).EndDate)
            .GreaterThanOrEqualTo(x => details(x).StartDate)
            .When(x => details(x).StartDate is not null && details(x).EndDate is not null)
            .WithMessage("End date can't be before the start date.")
            .OverridePropertyName("EndDate");
    }
}

internal static class ProjectResults
{
    /// <summary>Private projects are hidden from outsiders, so "not allowed" becomes "not found" for them.</summary>
    public static Error HideFrom(this Error error, ProjectAccess access) =>
        error == ProjectErrors.NotAllowed && !access.Project.IsVisibleTo(access.Actor) ? ProjectErrors.NotFound : error;
}
