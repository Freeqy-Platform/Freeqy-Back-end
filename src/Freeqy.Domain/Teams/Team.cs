using Freeqy.Domain.Common;

namespace Freeqy.Domain.Teams;

public enum TeamRole
{
    Owner = 1,
    Admin = 2,
    Member = 3
}

public enum TeamVisibility
{
    /// <summary>Listed in search, with a public page.</summary>
    Public = 1,

    /// <summary>Only members can see it. Everyone else gets "not found".</summary>
    Private = 2
}

public sealed record TeamInvitationCreated(Guid TeamId, Guid InvitationId, Guid InviteeId, Guid InvitedById) : IDomainEvent;

/// <summary>
/// The user joined, by accepting <paramref name="InvitationId"/> or through an accepted <paramref name="JoinRequestId"/>
/// (exactly one is set). <paramref name="AddedById"/> is the inviter or the manager who accepted the request.
/// </summary>
public sealed record TeamMemberJoined(
    Guid TeamId, Guid UserId, Guid AddedById, Guid? InvitationId = null, Guid? JoinRequestId = null) : IDomainEvent;

public sealed record TeamInvitationDeclined(Guid TeamId, Guid InvitationId, Guid InviteeId, Guid InvitedById) : IDomainEvent;

public sealed record TeamCreated(Guid TeamId) : IDomainEvent;

/// <summary>The user left (<paramref name="RemovedById"/> is null) or was removed by someone else.</summary>
public sealed record TeamMemberLeft(Guid TeamId, Guid UserId, Guid? RemovedById = null) : IDomainEvent;

public sealed record TeamMemberRoleChanged(Guid TeamId, Guid UserId, TeamRole Role, Guid ChangedById) : IDomainEvent;

/// <summary><paramref name="MemberIds"/>: the members at deletion time (their memberships are removed with the team).</summary>
public sealed record TeamDeleted(Guid TeamId, Guid DeletedById, IReadOnlyList<Guid> MemberIds) : IDomainEvent;

/// <summary>
/// A lasting group of users that can own projects. Rules:
/// <list type="bullet">
/// <item>Exactly one Owner. The Owner can do everything; Admins manage Members and invitations.</item>
/// <item>Users join by accepting an invitation or through a join request on one of the team's openings.</item>
/// <item>Per-user limits (teams joined, teams owned) span several teams, so handlers check them.</item>
/// </list>
/// </summary>
public sealed class Team : Entity, IAuditable, ISoftDeletable
{
    public const int NameMaxLength = 100;
    public const int DescriptionMaxLength = 2000;
    public const int MaxMembers = 50;
    public const int MaxMembershipsPerUser = 5;
    public const int MaxOwnedTeamsPerUser = 3;
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(14);

    private readonly List<TeamMember> _members = [];
    private readonly List<TeamInvitation> _invitations = [];

    private Team() { }

    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public TeamVisibility Visibility { get; private set; }

    /// <summary>
    /// Set by an admin (moderation). A suspended team is hidden from non-members (like a private one) and read-only for
    /// its members: no edits, invitations or new members.
    /// </summary>
    public DateTime? SuspendedAt { get; private set; }

    public bool IsSuspended => SuspendedAt is not null;

    /// <summary>Public and not suspended: what outsiders may see.</summary>
    public bool IsPublic => Visibility == TeamVisibility.Public && SuspendedAt is null;

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }

    public IReadOnlyCollection<TeamMember> Members => _members.AsReadOnly();
    public IReadOnlyCollection<TeamInvitation> Invitations => _invitations.AsReadOnly();

    public Guid OwnerId => _members.Single(m => m.Role == TeamRole.Owner).UserId;

    public static Team Create(string name, string? description, TeamVisibility visibility, Guid ownerId, DateTime now)
    {
        var team = new Team();
        team.SetDetails(name, description, visibility);
        team._members.Add(TeamMember.Create(team.Id, ownerId, TeamRole.Owner, now));
        team.Raise(new TeamCreated(team.Id));
        return team;
    }

    public static string Normalize(string name) =>
        string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    public TeamMember? MemberOf(Guid userId) => _members.FirstOrDefault(m => m.UserId == userId);

    public bool IsMember(Guid userId) => MemberOf(userId) is not null;

    /// <summary>Owner or Admin: may edit the team, invite people and remove Members.</summary>
    public bool CanManage(Guid userId) => MemberOf(userId)?.Role is TeamRole.Owner or TeamRole.Admin;

    public bool IsVisibleTo(Guid? userId) =>
        IsPublic || userId is { } id && IsMember(id);

    /// <summary>Admin only (the caller checks the role). Suspending twice changes nothing.</summary>
    public void Suspend(DateTime now)
    {
        if (IsSuspended)
            return;

        SuspendedAt = now;
    }

    public void Unsuspend()
    {
        if (!IsSuspended)
            return;

        SuspendedAt = null;
    }

    public Result Update(Guid actorId, string name, string? description, TeamVisibility visibility)
    {
        if (!CanManage(actorId))
            return TeamErrors.NotAllowed;

        if (IsSuspended)
            return TeamErrors.Suspended;

        SetDetails(name, description, visibility);
        return Result.Success();
    }

    public Result<TeamInvitation> Invite(Guid actorId, Guid inviteeId, TeamRole role, DateTime now)
    {
        var actor = MemberOf(actorId);
        if (actor is null || actor.Role == TeamRole.Member)
            return TeamErrors.NotAllowed;

        if (role == TeamRole.Owner)
            return TeamErrors.InvalidRole;

        // Only the owner hands out admin rights
        if (role == TeamRole.Admin && actor.Role != TeamRole.Owner)
            return TeamErrors.NotAllowed;

        if (IsSuspended)
            return TeamErrors.Suspended;

        if (IsMember(inviteeId))
            return TeamErrors.AlreadyMember;

        if (_invitations.Any(i => i.InviteeId == inviteeId && i.IsPending(now)))
            return TeamErrors.AlreadyInvited;

        if (_members.Count >= MaxMembers)
            return TeamErrors.TeamFull;

        var invitation = TeamInvitation.Create(Id, inviteeId, actorId, role, now, now + InvitationLifetime);
        _invitations.Add(invitation);
        Raise(new TeamInvitationCreated(Id, invitation.Id, inviteeId, actorId));

        return invitation;
    }

    /// <summary>The invitee accepts. The caller has already checked the per-user team limit.</summary>
    public Result Accept(Guid invitationId, Guid userId, DateTime now)
    {
        var invitation = _invitations.FirstOrDefault(i => i.Id == invitationId && i.InviteeId == userId);
        if (invitation is null)
            return TeamErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return TeamErrors.InvitationNotPending;

        if (IsSuspended)
            return TeamErrors.Suspended;

        if (IsMember(userId))
            return TeamErrors.AlreadyMember;

        if (_members.Count >= MaxMembers)
            return TeamErrors.TeamFull;

        invitation.Respond(InvitationStatus.Accepted, now);
        _members.Add(TeamMember.Create(Id, userId, invitation.Role, now));
        Raise(new TeamMemberJoined(Id, userId, invitation.InvitedById, InvitationId: invitation.Id));

        return Result.Success();
    }

    /// <summary>Why <paramref name="userId"/> can't join right now (already a member, full), or null. The per-user limit is the caller's.</summary>
    public Error? JoinBlocker(Guid userId) =>
        IsSuspended ? TeamErrors.Suspended
        : IsMember(userId) ? TeamErrors.AlreadyMember
        : _members.Count >= MaxMembers ? TeamErrors.TeamFull
        : null;

    /// <summary>
    /// An Owner/Admin accepted <paramref name="joinRequestId"/>: the applicant joins as Member.
    /// The caller has already checked the per-user team limit.
    /// </summary>
    public Result AddMemberFromRequest(Guid actorId, Guid userId, Guid joinRequestId, DateTime now)
    {
        if (!CanManage(actorId))
            return TeamErrors.NotAllowed;

        if (JoinBlocker(userId) is { } blocked)
            return blocked;

        _members.Add(TeamMember.Create(Id, userId, TeamRole.Member, now));
        Raise(new TeamMemberJoined(Id, userId, actorId, JoinRequestId: joinRequestId));
        return Result.Success();
    }

    public Result Decline(Guid invitationId, Guid userId, DateTime now)
    {
        var invitation = _invitations.FirstOrDefault(i => i.Id == invitationId && i.InviteeId == userId);
        if (invitation is null)
            return TeamErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return TeamErrors.InvitationNotPending;

        invitation.Respond(InvitationStatus.Declined, now);
        Raise(new TeamInvitationDeclined(Id, invitation.Id, userId, invitation.InvitedById));
        return Result.Success();
    }

    public Result CancelInvitation(Guid actorId, Guid invitationId, DateTime now)
    {
        if (!CanManage(actorId))
            return TeamErrors.NotAllowed;

        var invitation = _invitations.FirstOrDefault(i => i.Id == invitationId);
        if (invitation is null)
            return TeamErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return TeamErrors.InvitationNotPending;

        invitation.Respond(InvitationStatus.Cancelled, now);
        return Result.Success();
    }

    /// <summary>
    /// Cancels, without events or notifications, the pending invitations where one of the two users invited the other
    /// (used when one blocks the other). Returns how many were cancelled.
    /// </summary>
    public int CancelInvitationsBetween(Guid userA, Guid userB, DateTime now)
    {
        var cancelled = 0;
        foreach (var invitation in _invitations.Where(i => i.IsPending(now) &&
                     (i.InvitedById == userA && i.InviteeId == userB || i.InvitedById == userB && i.InviteeId == userA)))
        {
            invitation.Respond(InvitationStatus.Cancelled, now);
            cancelled++;
        }

        return cancelled;
    }

    /// <summary>Owner only. Promotes a Member to Admin or demotes an Admin.</summary>
    public Result ChangeRole(Guid actorId, Guid memberId, TeamRole role)
    {
        if (MemberOf(actorId)?.Role != TeamRole.Owner)
            return TeamErrors.NotAllowed;

        var member = MemberOf(memberId);
        if (member is null)
            return TeamErrors.MemberNotFound;

        if (member.Role == TeamRole.Owner)
            return TeamErrors.CannotChangeOwnerRole;

        if (role is not (TeamRole.Admin or TeamRole.Member))
            return TeamErrors.InvalidRole;

        member.ChangeRole(role);
        Raise(new TeamMemberRoleChanged(Id, memberId, role, actorId));
        return Result.Success();
    }

    /// <summary>Owner only. The new owner must already be a member; the old owner becomes an Admin.</summary>
    public Result TransferOwnership(Guid actorId, Guid newOwnerId)
    {
        var current = MemberOf(actorId);
        if (current?.Role != TeamRole.Owner)
            return TeamErrors.NotAllowed;

        var next = MemberOf(newOwnerId);
        if (next is null)
            return TeamErrors.MemberNotFound;

        if (next == current)
            return Result.Success();

        current.ChangeRole(TeamRole.Admin);
        next.ChangeRole(TeamRole.Owner);
        Raise(new TeamMemberRoleChanged(Id, actorId, TeamRole.Admin, actorId));
        Raise(new TeamMemberRoleChanged(Id, newOwnerId, TeamRole.Owner, actorId));
        return Result.Success();
    }

    /// <summary>The owner can remove anyone else; admins can remove plain members.</summary>
    public Result RemoveMember(Guid actorId, Guid memberId)
    {
        var actor = MemberOf(actorId);
        var member = MemberOf(memberId);
        if (actor is null)
            return TeamErrors.NotAllowed;

        if (member is null)
            return TeamErrors.MemberNotFound;

        if (member == actor)
            return Leave(actorId);

        var allowed = actor.Role == TeamRole.Owner || actor.Role == TeamRole.Admin && member.Role == TeamRole.Member;
        if (!allowed)
            return TeamErrors.NotAllowed;

        _members.Remove(member);
        Raise(new TeamMemberLeft(Id, memberId, actorId));
        return Result.Success();
    }

    public Result Leave(Guid userId)
    {
        var member = MemberOf(userId);
        if (member is null)
            return TeamErrors.MemberNotFound;

        if (member.Role == TeamRole.Owner)
            return TeamErrors.OwnerCannotLeave;

        _members.Remove(member);
        Raise(new TeamMemberLeft(Id, userId));
        return Result.Success();
    }

    public Result Delete(Guid actorId)
    {
        if (MemberOf(actorId)?.Role != TeamRole.Owner)
            return TeamErrors.NotAllowed;

        // The persistence layer turns the delete into a soft delete
        Raise(new TeamDeleted(Id, actorId, _members.Select(m => m.UserId).ToList()));
        return Result.Success();
    }

    private void SetDetails(string name, string? description, TeamVisibility visibility)
    {
        Name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        NormalizedName = Normalize(name);
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        Visibility = visibility;
    }
}

public sealed class TeamMember : Entity
{
    private TeamMember() { }

    public Guid TeamId { get; private set; }
    public Guid UserId { get; private set; }
    public TeamRole Role { get; private set; }
    public DateTime JoinedAt { get; private set; }

    internal static TeamMember Create(Guid teamId, Guid userId, TeamRole role, DateTime now) =>
        new() { TeamId = teamId, UserId = userId, Role = role, JoinedAt = now };

    internal void ChangeRole(TeamRole role) => Role = role;
}

public sealed class TeamInvitation : Entity
{
    private TeamInvitation() { }

    public Guid TeamId { get; private set; }
    public Guid InviteeId { get; private set; }
    public Guid InvitedById { get; private set; }
    public TeamRole Role { get; private set; }
    public InvitationStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime? RespondedAt { get; private set; }

    public bool IsPending(DateTime now) => Status == InvitationStatus.Pending && now < ExpiresAt;

    internal static TeamInvitation Create(Guid teamId, Guid inviteeId, Guid invitedById, TeamRole role, DateTime now, DateTime expiresAt) =>
        new()
        {
            TeamId = teamId,
            InviteeId = inviteeId,
            InvitedById = invitedById,
            Role = role,
            Status = InvitationStatus.Pending,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

    internal void Respond(InvitationStatus status, DateTime now)
    {
        Status = status;
        RespondedAt = now;
    }
}
