using System.Linq.Expressions;
using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Common;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Teams;

/// <param name="MyRole">The caller's role, or null when they aren't a member.</param>
public sealed record TeamSummaryResponse(
    Guid Id, string Name, string? Description, TeamVisibility Visibility, int MemberCount, TeamRole? MyRole);

public sealed record TeamMemberResponse(
    Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, TeamRole Role, DateTime JoinedAt);

public sealed record TeamDetailsResponse(
    Guid Id,
    string Name,
    string? Description,
    TeamVisibility Visibility,
    DateTime CreatedAt,
    TeamRole? MyRole,
    IReadOnlyList<TeamMemberResponse> Members,
    bool IsSuspended = false);

public sealed record TeamInvitationResponse(
    Guid Id,
    Guid TeamId,
    string TeamName,
    Guid InviteeId,
    string InviteeUserName,
    Guid InvitedById,
    string InvitedByUserName,
    TeamRole Role,
    InvitationStatus Status,
    DateTime CreatedAt,
    DateTime ExpiresAt);

internal static class TeamQueries
{
    /// <summary>Loads a live team with its members and the invitations matching <paramref name="invitations"/> (none by default).</summary>
    public static async Task<Team?> LoadTeamAsync(
        this IApplicationDbContext db,
        Guid teamId,
        CancellationToken cancellationToken,
        Expression<Func<TeamInvitation, bool>>? invitations = null)
    {
        var team = await db.Teams.Include(t => t.Members).FirstOrDefaultAsync(t => t.Id == teamId, cancellationToken);

        // Tracked invitations are attached to team.Invitations by EF's relationship fix-up
        if (team is not null && invitations is not null)
            await db.TeamInvitations.Where(i => i.TeamId == teamId).Where(invitations).LoadAsync(cancellationToken);

        return team;
    }

    /// <summary>Teams (live ones only) the user belongs to.</summary>
    public static Task<int> MembershipCountAsync(this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.TeamMembers.CountAsync(m => m.UserId == userId && db.Teams.Any(t => t.Id == m.TeamId), cancellationToken);

    public static Task<int> OwnedCountAsync(this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.TeamMembers.CountAsync(
            m => m.UserId == userId && m.Role == TeamRole.Owner && db.Teams.Any(t => t.Id == m.TeamId), cancellationToken);

    public static Task<bool> TeamNameTakenAsync(this IApplicationDbContext db, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var normalized = Team.Normalize(name);
        return db.Teams.AnyAsync(t => t.NormalizedName == normalized && t.Id != exceptId, cancellationToken);
    }

    public static async Task<IReadOnlyList<TeamMemberResponse>> MembersAsync(
        this IApplicationDbContext db, Guid teamId, CancellationToken cancellationToken) =>
        await db.TeamMembers
            .Where(m => m.TeamId == teamId)
            .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { m, u })
            // Roles are stored as text, so rank them explicitly: Owner, Admins, then Members
            .OrderBy(x => x.m.Role == TeamRole.Owner ? 0 : x.m.Role == TeamRole.Admin ? 1 : 2)
            .ThenBy(x => x.m.JoinedAt)
            .Select(x => new TeamMemberResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl, x.m.Role, x.m.JoinedAt))
            .ToListAsync(cancellationToken);

    /// <summary>Invitations as the API shows them, with team and user names filled in.</summary>
    public static IQueryable<TeamInvitationResponse> ToResponses(this IQueryable<TeamInvitation> invitations, IApplicationDbContext db) =>
        from i in invitations
        join t in db.Teams on i.TeamId equals t.Id
        join invitee in db.Users on i.InviteeId equals invitee.Id
        join inviter in db.Users on i.InvitedById equals inviter.Id
        orderby i.CreatedAt descending
        select new TeamInvitationResponse(
            i.Id, t.Id, t.Name, invitee.Id, invitee.UserName!, inviter.Id, inviter.UserName!,
            i.Role, i.Status, i.CreatedAt, i.ExpiresAt);
}

internal static class TeamRules
{
    public static void TeamDetails<T>(
        this AbstractValidator<T> validator,
        Expression<Func<T, string>> name,
        Expression<Func<T, string?>> description,
        Expression<Func<T, TeamVisibility>> visibility)
    {
        validator.RuleFor(name).NotEmpty()
            .Must(n => Team.Normalize(n).Length is > 0 and <= Team.NameMaxLength)
            .WithMessage($"Name must be 1 to {Team.NameMaxLength} characters.");
        validator.RuleFor(description).MaximumLength(Team.DescriptionMaxLength);
        validator.RuleFor(visibility).IsInEnum();
    }
}

internal static class TeamResults
{
    /// <summary>Private teams are hidden from outsiders, so "not allowed" becomes "not found" for them.</summary>
    public static Error HideFrom(this Error error, Team team, Guid userId) =>
        error == TeamErrors.NotAllowed && !team.IsVisibleTo(userId) ? TeamErrors.NotFound : error;
}
