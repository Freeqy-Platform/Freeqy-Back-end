using Freeqy.Domain.Common;

namespace Freeqy.Domain.Projects;

/// <summary>A manager invited <paramref name="Email"/> (who may not have an account yet) to supervise the project.</summary>
public sealed record SupervisorInvited(Guid ProjectId, Guid InvitationId, string Email, Guid InvitedById) : IDomainEvent;

public sealed record SupervisorJoined(Guid ProjectId, Guid UserId, Guid InvitedById) : IDomainEvent;

/// <summary>The supervisor left (<paramref name="RemovedById"/> is null) or a manager removed them.</summary>
public sealed record SupervisorRemoved(Guid ProjectId, Guid UserId, Guid? RemovedById) : IDomainEvent;

/// <summary>
/// Supervisors: people invited by email who read everything in the project (even a private one) and review its
/// milestones. They aren't members, so they don't count toward <see cref="MaxMembers"/> and never manage or edit.
/// </summary>
public sealed partial class Project
{
    public const int MaxSupervisors = 2;
    public static readonly TimeSpan SupervisorInvitationLifetime = TimeSpan.FromDays(14);

    private readonly List<ProjectSupervisor> _supervisors = [];
    private readonly List<SupervisorInvitation> _supervisorInvitations = [];

    public IReadOnlyCollection<ProjectSupervisor> Supervisors => _supervisors.AsReadOnly();

    /// <summary>Loaded only when a handler asks for them.</summary>
    public IReadOnlyCollection<SupervisorInvitation> SupervisorInvitations => _supervisorInvitations.AsReadOnly();

    public bool IsSupervisor(Guid userId) => _supervisors.Any(s => s.UserId == userId);

    /// <summary>
    /// Managers invite an email address. Supervisors plus pending invitations stay within <see cref="MaxSupervisors"/>.
    /// Needs the pending invitations loaded. The handler checks the email isn't already a supervisor's.
    /// </summary>
    public Result<SupervisorInvitation> InviteSupervisor(ProjectActor actor, string email, string normalizedEmail, DateTime now)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        if (Status == ProjectStatus.Archived)
            return ProjectErrors.Archived;

        var pending = _supervisorInvitations.Where(i => i.IsPending(now)).ToList();
        if (pending.Any(i => i.NormalizedEmail == normalizedEmail))
            return ProjectErrors.AlreadyInvited;

        if (_supervisors.Count + pending.Count >= MaxSupervisors)
            return ProjectErrors.SupervisorsFull;

        var invitation = SupervisorInvitation.Create(Id, email.Trim(), normalizedEmail, actor.UserId, now, now + SupervisorInvitationLifetime);
        _supervisorInvitations.Add(invitation);
        Raise(new SupervisorInvited(Id, invitation.Id, invitation.Email, actor.UserId));
        return invitation;
    }

    /// <summary>
    /// The signed-in user whose confirmed email matches accepts. <paramref name="accepter"/> is their actor:
    /// members (and the owning team's managers) can't also supervise.
    /// </summary>
    public Result AcceptSupervisorInvitation(Guid invitationId, ProjectActor accepter, string normalizedEmail, DateTime now)
    {
        var invitation = _supervisorInvitations.FirstOrDefault(i => i.Id == invitationId && i.NormalizedEmail == normalizedEmail);
        if (invitation is null)
            return ProjectErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return ProjectErrors.InvitationNotPending;

        if (IsSuspended)
            return ProjectErrors.Suspended;

        if (Status == ProjectStatus.Archived)
            return ProjectErrors.Archived;

        if (accepter.Role is not null)
            return ProjectErrors.AlreadyMember;

        if (accepter.IsSupervisor)
            return ProjectErrors.AlreadySupervisor;

        if (_supervisors.Count >= MaxSupervisors)
            return ProjectErrors.SupervisorsFull;

        invitation.Respond(InvitationStatus.Accepted, now);
        _supervisors.Add(ProjectSupervisor.Create(Id, accepter.UserId, invitation.InvitedById, now));
        Raise(new SupervisorJoined(Id, accepter.UserId, invitation.InvitedById));
        return Result.Success();
    }

    public Result DeclineSupervisorInvitation(Guid invitationId, string normalizedEmail, DateTime now)
    {
        var invitation = _supervisorInvitations.FirstOrDefault(i => i.Id == invitationId && i.NormalizedEmail == normalizedEmail);
        if (invitation is null)
            return ProjectErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return ProjectErrors.InvitationNotPending;

        invitation.Respond(InvitationStatus.Declined, now);
        return Result.Success();
    }

    public Result CancelSupervisorInvitation(ProjectActor actor, Guid invitationId, DateTime now)
    {
        if (!actor.CanManage)
            return ProjectErrors.NotAllowed;

        var invitation = _supervisorInvitations.FirstOrDefault(i => i.Id == invitationId);
        if (invitation is null)
            return ProjectErrors.InvitationNotFound;

        if (!invitation.IsPending(now))
            return ProjectErrors.InvitationNotPending;

        invitation.Respond(InvitationStatus.Cancelled, now);
        return Result.Success();
    }

    /// <summary>Managers remove a supervisor; a supervisor removes themself (leaves).</summary>
    public Result RemoveSupervisor(ProjectActor actor, Guid userId)
    {
        var supervisor = _supervisors.FirstOrDefault(s => s.UserId == userId);
        var leaving = actor.UserId == userId;
        if (!actor.CanManage && !leaving)
            return ProjectErrors.NotAllowed;

        if (supervisor is null)
            return ProjectErrors.SupervisorNotFound;

        _supervisors.Remove(supervisor);
        Raise(new SupervisorRemoved(Id, userId, leaving ? null : actor.UserId));
        return Result.Success();
    }
}

public sealed class ProjectSupervisor : Entity
{
    private ProjectSupervisor() { }

    public Guid ProjectId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid InvitedById { get; private set; }
    public DateTime JoinedAt { get; private set; }

    internal static ProjectSupervisor Create(Guid projectId, Guid userId, Guid invitedById, DateTime now) =>
        new() { ProjectId = projectId, UserId = userId, InvitedById = invitedById, JoinedAt = now };
}

/// <summary>An invitation to supervise, addressed to an email (the person may sign up later with it).</summary>
public sealed class SupervisorInvitation : Entity
{
    public const int EmailMaxLength = 256;

    private SupervisorInvitation() { }

    public Guid ProjectId { get; private set; }
    public string Email { get; private set; } = string.Empty;

    /// <summary>Upper-case, like Identity's NormalizedEmail, to match the accepting account.</summary>
    public string NormalizedEmail { get; private set; } = string.Empty;

    public Guid InvitedById { get; private set; }
    public InvitationStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime? RespondedAt { get; private set; }

    public bool IsPending(DateTime now) => Status == InvitationStatus.Pending && now < ExpiresAt;

    public static string Normalize(string email) => email.Trim().ToUpperInvariant();

    internal static SupervisorInvitation Create(Guid projectId, string email, string normalizedEmail, Guid invitedById, DateTime now, DateTime expiresAt) =>
        new()
        {
            ProjectId = projectId,
            Email = email,
            NormalizedEmail = normalizedEmail,
            InvitedById = invitedById,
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
