using Freeqy.Domain.Common;
using Freeqy.Domain.Teams;

namespace Freeqy.Domain.Projects;

public enum ProjectOwnerType
{
    User = 1,
    Team = 2
}

public enum ProjectVisibility
{
    /// <summary>Listed in search, with a public page.</summary>
    Public = 1,

    /// <summary>Only members (and the owning team's Owner/Admins) can see it. Everyone else gets "not found".</summary>
    Private = 2
}

public enum ProjectStatus
{
    Planning = 1,
    Active = 2,
    Completed = 3,

    /// <summary>Paused or abandoned: still readable, but takes no new members or invitations.</summary>
    Archived = 4
}

/// <summary>What kind of project it is. A Graduation project starts with the template milestones.</summary>
public enum ProjectType
{
    Personal = 1,
    Graduation = 2,
    Freelance = 3
}

public enum ProjectRole
{
    /// <summary>
    /// Full control. Held by the owning user on a user-owned project, and by the owning team's
    /// Owner and Admins on a team-owned project (they don't need a membership row for it).
    /// </summary>
    Owner = 1,

    /// <summary>Edits the project, changes its status, invites and removes Members.</summary>
    Lead = 2,
    Member = 3
}

public sealed record ProjectInvitationCreated(Guid ProjectId, Guid InvitationId, Guid InviteeId, Guid InvitedById) : IDomainEvent;

/// <summary>
/// The user joined, by accepting <paramref name="InvitationId"/> or through an accepted <paramref name="JoinRequestId"/>
/// (exactly one is set). <paramref name="AddedById"/> is the inviter or the manager who accepted the request.
/// <paramref name="Role"/> is the role they joined with.
/// </summary>
public sealed record ProjectMemberJoined(
    Guid ProjectId, Guid UserId, Guid AddedById, Guid? InvitationId = null, Guid? JoinRequestId = null,
    ProjectRole Role = ProjectRole.Member) : IDomainEvent;

public sealed record ProjectInvitationDeclined(Guid ProjectId, Guid InvitationId, Guid InviteeId, Guid InvitedById) : IDomainEvent;

public sealed record ProjectMemberRoleChanged(Guid ProjectId, Guid UserId, ProjectRole Role, Guid ChangedById) : IDomainEvent;

public sealed record ProjectMovedToTeam(Guid ProjectId, Guid FromUserId, Guid TeamId) : IDomainEvent;

public sealed record ProjectCreated(Guid ProjectId, Guid CreatedById) : IDomainEvent;

/// <summary>The project's details (name, description, visibility, type, dates, category, technologies) were edited.</summary>
public sealed record ProjectUpdated(Guid ProjectId, Guid UpdatedById) : IDomainEvent;

public sealed record ProjectStatusChanged(Guid ProjectId, Guid ChangedById, ProjectStatus FromStatus, ProjectStatus Status) : IDomainEvent;

/// <summary>The user left (<paramref name="RemovedById"/> is null) or was removed by someone else.</summary>
public sealed record ProjectMemberLeft(Guid ProjectId, Guid UserId, Guid? RemovedById = null) : IDomainEvent;

/// <summary><paramref name="MemberIds"/>: the members at deletion time (their memberships are removed with the project).</summary>
public sealed record ProjectDeleted(Guid ProjectId, Guid DeletedById, IReadOnlyList<Guid> MemberIds) : IDomainEvent;

/// <summary>
/// What a user may do in a project. Only <see cref="Project.ActorFor"/> creates one, so the
/// team-manager rule for team-owned projects is applied in a single place.
/// </summary>
public sealed record ProjectActor
{
    internal ProjectActor(Guid userId, ProjectRole? role, bool isSupervisor = false)
    {
        UserId = userId;
        Role = role;
        IsSupervisor = isSupervisor;
    }

    public Guid UserId { get; }

    /// <summary>
    /// A supervisor of the project. Supervisors aren't members (<see cref="Role"/> is null): they read everything and
    /// review milestones, but don't change the project.
    /// </summary>
    public bool IsSupervisor { get; }

    /// <summary>The effective role, or null for outsiders.</summary>
    public ProjectRole? Role { get; }

    public bool IsOwner => Role == ProjectRole.Owner;

    /// <summary>Owner or Lead.</summary>
    public bool CanManage => Role is ProjectRole.Owner or ProjectRole.Lead;
}

/// <summary>
/// A project owned by a user or by a team. Rules:
/// <list type="bullet">
/// <item>User-owned: the owner is a member with role Owner. Team-owned: the team's Owner/Admins act as Owner;
/// the project keeps its own member list (Leads and Members) that plain team members join by invitation.</item>
/// <item>Owner does everything; Leads edit, change status, invite and remove Members.</item>
/// <item>Ownership only moves from a user to a team; the user stays on as Lead.</item>
/// <item>Per-owner limits span several projects, so handlers check them.</item>
/// </list>
/// </summary>
public sealed partial class Project : Entity, IAuditable, ISoftDeletable
{
    public const int NameMaxLength = 150;
    public const int DescriptionMaxLength = 4000;
    public const int MaxTechnologies = 20;
    public const int MaxMembers = 30;
    public const int MaxOwnedProjects = 10;
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(14);

    private readonly List<ProjectMember> _members = [];
    private readonly List<ProjectInvitation> _invitations = [];
    private readonly List<ProjectTechnology> _technologies = [];

    private Project() { }

    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public ProjectVisibility Visibility { get; private set; }
    public ProjectStatus Status { get; private set; }
    public ProjectType Type { get; private set; }
    public Guid CategoryId { get; private set; }
    public DateOnly? StartDate { get; private set; }
    public DateOnly? EndDate { get; private set; }

    public ProjectOwnerType OwnerType { get; private set; }

    /// <summary>Set when <see cref="OwnerType"/> is User.</summary>
    public Guid? OwnerUserId { get; private set; }

    /// <summary>Set when <see cref="OwnerType"/> is Team.</summary>
    public Guid? OwnerTeamId { get; private set; }

    /// <summary>
    /// Set by an admin (moderation). A suspended project is hidden from everyone but its members, managers and supervisors
    /// (like a private one) and is read-only for them: no edits, status changes, invitations or new members.
    /// </summary>
    public DateTime? SuspendedAt { get; private set; }

    public bool IsSuspended => SuspendedAt is not null;

    /// <summary>Public and not suspended: what outsiders may see.</summary>
    public bool IsPublic => Visibility == ProjectVisibility.Public && SuspendedAt is null;

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }

    public IReadOnlyCollection<ProjectMember> Members => _members.AsReadOnly();
    public IReadOnlyCollection<ProjectInvitation> Invitations => _invitations.AsReadOnly();
    public IReadOnlyCollection<ProjectTechnology> Technologies => _technologies.AsReadOnly();

    /// <summary>A project owned by <paramref name="ownerId"/>, who becomes its Owner member.</summary>
    public static Project CreateForUser(ProjectDetails details, Guid ownerId, DateTime now)
    {
        var project = new Project { OwnerType = ProjectOwnerType.User, OwnerUserId = ownerId, Status = ProjectStatus.Planning };
        project.SetDetails(details);
        project._members.Add(ProjectMember.Create(project.Id, ownerId, ProjectRole.Owner, now));
        project.Raise(new ProjectCreated(project.Id, ownerId));
        return project;
    }

    /// <summary>A project owned by <paramref name="team"/>. The creator must manage the team and joins as Lead.</summary>
    public static Result<Project> CreateForTeam(ProjectDetails details, Team team, Guid creatorId, DateTime now)
    {
        if (!team.CanManage(creatorId))
            return ProjectErrors.NotTeamManager;

        if (team.IsSuspended)
            return TeamErrors.Suspended;

        var project = new Project { OwnerType = ProjectOwnerType.Team, OwnerTeamId = team.Id, Status = ProjectStatus.Planning };
        project.SetDetails(details);
        project._members.Add(ProjectMember.Create(project.Id, creatorId, ProjectRole.Lead, now));
        project.Raise(new ProjectCreated(project.Id, creatorId));
        return project;
    }

    public static string Normalize(string name) => Clean(name).ToUpperInvariant();

    /// <summary>
    /// The caller's rights. For a team-owned project pass the owning team (with its members loaded);
    /// its Owner and Admins count as project Owners.
    /// </summary>
    public ProjectActor ActorFor(Guid userId, Team? owningTeam)
    {
        if (OwnerType == ProjectOwnerType.Team)
        {
            if (owningTeam is null || owningTeam.Id != OwnerTeamId)
                throw new InvalidOperationException("A team-owned project needs its owning team to resolve access.");

            if (owningTeam.CanManage(userId))
                return new ProjectActor(userId, ProjectRole.Owner);
        }

        var role = MemberOf(userId)?.Role;
        return new ProjectActor(userId, role, role is null && IsSupervisor(userId));
    }

    public ProjectMember? MemberOf(Guid userId) => _members.FirstOrDefault(m => m.UserId == userId);

    public bool IsMember(Guid userId) => MemberOf(userId) is not null;

    public bool IsVisibleTo(ProjectActor actor) => IsPublic || actor.Role is not null || actor.IsSupervisor;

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

    public Result Update(ProjectActor actor, ProjectDetails details)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        SetDetails(details);
        Raise(new ProjectUpdated(Id, actor.UserId));
        return Result.Success();
    }

    /// <summary>Setting the current status again changes nothing and raises no event.</summary>
    public Result ChangeStatus(ProjectActor actor, ProjectStatus status)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        if (status == Status)
            return Result.Success();

        var from = Status;
        Status = status;
        Raise(new ProjectStatusChanged(Id, actor.UserId, from, status));
        return Result.Success();
    }

    public Result<ProjectInvitation> Invite(ProjectActor actor, Guid inviteeId, ProjectRole role, DateTime now)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        if (role == ProjectRole.Owner)
            return ProjectErrors.InvalidRole;

        // Only the owner hands out the Lead role
        if (role == ProjectRole.Lead && !actor.IsOwner)
            return ProjectErrors.NotAllowed;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        if (Status == ProjectStatus.Archived)
            return ProjectErrors.Archived;

        if (IsMember(inviteeId))
            return ProjectErrors.AlreadyMember;

        if (_invitations.Any(i => i.InviteeId == inviteeId && i.IsPending(now)))
            return ProjectErrors.AlreadyInvited;

        if (_members.Count >= MaxMembers)
            return ProjectErrors.ProjectFull;

        var invitation = ProjectInvitation.Create(Id, inviteeId, actor.UserId, role, now, now + InvitationLifetime);
        _invitations.Add(invitation);
        Raise(new ProjectInvitationCreated(Id, invitation.Id, inviteeId, actor.UserId));

        return invitation;
    }

    public Result Accept(Guid invitationId, Guid userId, DateTime now)
    {
        var invitation = _invitations.FirstOrDefault(i => i.Id == invitationId && i.InviteeId == userId);
        if (invitation is null)
            return ProjectErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return ProjectErrors.InvitationNotPending;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        if (Status == ProjectStatus.Archived)
            return ProjectErrors.Archived;

        if (IsMember(userId))
            return ProjectErrors.AlreadyMember;

        if (_members.Count >= MaxMembers)
            return ProjectErrors.ProjectFull;

        invitation.Respond(InvitationStatus.Accepted, now);
        _members.Add(ProjectMember.Create(Id, userId, invitation.Role, now));
        Raise(new ProjectMemberJoined(Id, userId, invitation.InvitedById, InvitationId: invitation.Id, Role: invitation.Role));

        return Result.Success();
    }

    /// <summary>
    /// Why <paramref name="userId"/> can't join right now (archived, already a member, full), or null.
    /// Team managers of a team-owned project aren't members here; the opening scope covers them.
    /// </summary>
    public Error? JoinBlocker(Guid userId) =>
        IsSuspended ? ProjectErrors.Suspended
        : Status == ProjectStatus.Archived ? ProjectErrors.Archived
        : IsMember(userId) ? ProjectErrors.AlreadyMember
        : _members.Count >= MaxMembers ? ProjectErrors.ProjectFull
        : null;

    /// <summary>A manager accepted <paramref name="joinRequestId"/>: the applicant joins as Member.</summary>
    public Result AddMemberFromRequest(ProjectActor actor, Guid userId, Guid joinRequestId, DateTime now)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        if (JoinBlocker(userId) is { } blocked)
            return blocked;

        _members.Add(ProjectMember.Create(Id, userId, ProjectRole.Member, now));
        Raise(new ProjectMemberJoined(Id, userId, actor.UserId, JoinRequestId: joinRequestId));
        return Result.Success();
    }

    public Result Decline(Guid invitationId, Guid userId, DateTime now)
    {
        var invitation = _invitations.FirstOrDefault(i => i.Id == invitationId && i.InviteeId == userId);
        if (invitation is null)
            return ProjectErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return ProjectErrors.InvitationNotPending;

        invitation.Respond(InvitationStatus.Declined, now);
        Raise(new ProjectInvitationDeclined(Id, invitation.Id, userId, invitation.InvitedById));
        return Result.Success();
    }

    public Result CancelInvitation(ProjectActor actor, Guid invitationId, DateTime now)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        var invitation = _invitations.FirstOrDefault(i => i.Id == invitationId);
        if (invitation is null)
            return ProjectErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return ProjectErrors.InvitationNotPending;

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

    /// <summary>Owner only. Makes a member Lead or Member.</summary>
    public Result ChangeRole(ProjectActor actor, Guid memberId, ProjectRole role)
    {
        if (!actor.IsOwner)
            return ProjectErrors.NotAllowed;

        var member = MemberOf(memberId);
        if (member is null)
            return ProjectErrors.MemberNotFound;

        if (member.Role == ProjectRole.Owner)
            return ProjectErrors.CannotChangeOwnerRole;

        if (role is not (ProjectRole.Lead or ProjectRole.Member))
            return ProjectErrors.InvalidRole;

        member.ChangeRole(role);
        Raise(new ProjectMemberRoleChanged(Id, memberId, role, actor.UserId));
        return Result.Success();
    }

    /// <summary>The owner removes anyone except the owner member; leads remove plain members. Removing yourself is leaving.</summary>
    public Result RemoveMember(ProjectActor actor, Guid memberId)
    {
        if (actor.Role is null)
            return ProjectErrors.NotAllowed;

        var member = MemberOf(memberId);
        if (member is null)
            return ProjectErrors.MemberNotFound;

        if (memberId == actor.UserId)
            return Leave(actor.UserId);

        var allowed = member.Role != ProjectRole.Owner &&
                      (actor.IsOwner || actor.Role == ProjectRole.Lead && member.Role == ProjectRole.Member);
        if (!allowed)
            return ProjectErrors.NotAllowed;

        _members.Remove(member);
        Raise(new ProjectMemberLeft(Id, memberId, actor.UserId));
        return Result.Success();
    }

    public Result Leave(Guid userId)
    {
        var member = MemberOf(userId);
        if (member is null)
            return ProjectErrors.MemberNotFound;

        if (member.Role == ProjectRole.Owner)
            return ProjectErrors.OwnerCannotLeave;

        _members.Remove(member);
        Raise(new ProjectMemberLeft(Id, userId));
        return Result.Success();
    }

    public Result Delete(ProjectActor actor)
    {
        if (!actor.IsOwner)
            return ProjectErrors.NotAllowed;

        // Kept as evidence while an admin's suspension lasts
        if (IsSuspended)
            return ProjectErrors.Suspended;

        // The persistence layer turns the delete into a soft delete
        Raise(new ProjectDeleted(Id, actor.UserId, _members.Select(m => m.UserId).ToList()));
        return Result.Success();
    }

    /// <summary>
    /// Moves a user-owned project to <paramref name="team"/>. Only the owning user can do it, and only
    /// into a team they manage. They stay in the project as Lead. The caller checks the team's project limit.
    /// </summary>
    public Result MoveToTeam(ProjectActor actor, Team team)
    {
        if (OwnerType != ProjectOwnerType.User)
            return actor.IsOwner ? ProjectErrors.AlreadyTeamOwned : ProjectErrors.NotAllowed;

        if (!actor.IsOwner || OwnerUserId != actor.UserId)
            return ProjectErrors.NotAllowed;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        if (team.IsSuspended)
            return TeamErrors.Suspended;

        if (!team.CanManage(actor.UserId))
            return ProjectErrors.NotTeamManager;

        MemberOf(actor.UserId)!.ChangeRole(ProjectRole.Lead);
        OwnerType = ProjectOwnerType.Team;
        OwnerUserId = null;
        OwnerTeamId = team.Id;
        Raise(new ProjectMovedToTeam(Id, actor.UserId, team.Id));

        return Result.Success();
    }

    private void SetDetails(ProjectDetails details)
    {
        Name = Clean(details.Name);
        NormalizedName = Normalize(details.Name);
        Description = string.IsNullOrWhiteSpace(details.Description) ? null : details.Description.Trim();
        Visibility = details.Visibility;
        Type = details.Type;
        CategoryId = details.CategoryId;
        StartDate = details.StartDate;
        EndDate = details.EndDate;

        var wanted = details.TechnologyIds.Distinct().ToHashSet();
        _technologies.RemoveAll(t => !wanted.Contains(t.TechnologyId));
        foreach (var technologyId in wanted.Where(id => _technologies.All(t => t.TechnologyId != id)))
            _technologies.Add(new ProjectTechnology(Id, technologyId));
    }

    private static string Clean(string name) =>
        string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>The editable part of a project.</summary>
public sealed record ProjectDetails(
    string Name,
    string? Description,
    ProjectVisibility Visibility,
    Guid CategoryId,
    IReadOnlyCollection<Guid> TechnologyIds,
    DateOnly? StartDate = null,
    DateOnly? EndDate = null,
    ProjectType Type = ProjectType.Personal);

public sealed class ProjectMember : Entity
{
    private ProjectMember() { }

    public Guid ProjectId { get; private set; }
    public Guid UserId { get; private set; }
    public ProjectRole Role { get; private set; }
    public DateTime JoinedAt { get; private set; }

    internal static ProjectMember Create(Guid projectId, Guid userId, ProjectRole role, DateTime now) =>
        new() { ProjectId = projectId, UserId = userId, Role = role, JoinedAt = now };

    internal void ChangeRole(ProjectRole role) => Role = role;
}

public sealed class ProjectInvitation : Entity
{
    private ProjectInvitation() { }

    public Guid ProjectId { get; private set; }
    public Guid InviteeId { get; private set; }
    public Guid InvitedById { get; private set; }
    public ProjectRole Role { get; private set; }
    public InvitationStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime? RespondedAt { get; private set; }

    public bool IsPending(DateTime now) => Status == InvitationStatus.Pending && now < ExpiresAt;

    internal static ProjectInvitation Create(Guid projectId, Guid inviteeId, Guid invitedById, ProjectRole role, DateTime now, DateTime expiresAt) =>
        new()
        {
            ProjectId = projectId,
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

/// <summary>A technology used by a project. The technology itself lives in the catalog.</summary>
public sealed class ProjectTechnology
{
    private ProjectTechnology() { }

    internal ProjectTechnology(Guid projectId, Guid technologyId)
    {
        ProjectId = projectId;
        TechnologyId = technologyId;
    }

    public Guid ProjectId { get; private set; }
    public Guid TechnologyId { get; private set; }
}
