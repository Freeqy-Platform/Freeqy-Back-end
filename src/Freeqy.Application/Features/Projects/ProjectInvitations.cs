using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Projects;

// ---------- Invite ----------

/// <summary>
/// Owner or Lead invites a registered user. Only the Owner can invite someone as Lead.
/// Invitations expire after 14 days; archived projects take none. Users blocked either way with the inviter can't be invited (403).
/// </summary>
public sealed record InviteToProjectCommand(Guid ProjectId, Guid UserId, ProjectRole Role = ProjectRole.Member) : ICommand<Guid>;

internal sealed class InviteToProjectCommandValidator : AbstractValidator<InviteToProjectCommand>
{
    public InviteToProjectCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Role).IsInEnum();
    }
}

public sealed class InviteToProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<InviteToProjectCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(InviteToProjectCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken,
            invitations: i => i.InviteeId == command.UserId && i.Status == InvitationStatus.Pending);
        if (access is null)
            return ProjectErrors.NotFound;

        if (!access.Actor.CanManage)
            return ProjectErrors.NotAllowed.HideFrom(access);

        var inviteeExists = await db.Users.AnyAsync(
            u => u.Id == command.UserId && u.EmailConfirmed && u.BlockedAt == null, cancellationToken);
        if (!inviteeExists)
            return ProjectErrors.InviteeNotFound;

        if (await db.IsBlockedBetweenAsync(access.Actor.UserId, command.UserId, cancellationToken))
            return UserBlockErrors.Blocked;

        var invitation = access.Project.Invite(access.Actor, command.UserId, command.Role, timeProvider.GetUtcNow().UtcDateTime);
        if (invitation.IsFailure)
            return invitation.Error;

        await db.SaveChangesAsync(cancellationToken);
        return invitation.Value.Id;
    }
}

// ---------- Cancel ----------

public sealed record CancelProjectInvitationCommand(Guid ProjectId, Guid InvitationId) : ICommand;

public sealed class CancelProjectInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CancelProjectInvitationCommand>
{
    public async ValueTask<Result> Handle(CancelProjectInvitationCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken,
            invitations: i => i.Id == command.InvitationId);
        if (access is null)
            return ProjectErrors.NotFound;

        var cancelled = access.Project.CancelInvitation(access.Actor, command.InvitationId, timeProvider.GetUtcNow().UtcDateTime);
        if (cancelled.IsFailure)
            return cancelled.Error.HideFrom(access);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Project's pending invitations ----------

/// <summary>Owner or Lead: invitations still waiting for an answer.</summary>
public sealed record ListProjectInvitationsQuery(Guid ProjectId) : IQuery<IReadOnlyList<ProjectInvitationResponse>>;

public sealed class ListProjectInvitationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListProjectInvitationsQuery, IReadOnlyList<ProjectInvitationResponse>>
{
    public async ValueTask<Result<IReadOnlyList<ProjectInvitationResponse>>> Handle(ListProjectInvitationsQuery query, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(query.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (!access.Actor.CanManage)
            return ProjectErrors.NotAllowed.HideFrom(access);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        return await db.ProjectInvitations
            .Where(i => i.ProjectId == query.ProjectId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
            .ToResponses(db)
            .ToListAsync(cancellationToken);
    }
}

// ---------- My invitations ----------

/// <summary>The caller's pending, unexpired project invitations.</summary>
public sealed record ListMyProjectInvitationsQuery : IQuery<IReadOnlyList<ProjectInvitationResponse>>;

public sealed class ListMyProjectInvitationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListMyProjectInvitationsQuery, IReadOnlyList<ProjectInvitationResponse>>
{
    public async ValueTask<Result<IReadOnlyList<ProjectInvitationResponse>>> Handle(ListMyProjectInvitationsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        return await db.ProjectInvitations
            .Where(i => i.InviteeId == userId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
            .ToResponses(db)
            .ToListAsync(cancellationToken);
    }
}

// ---------- Accept / decline ----------

public sealed record AcceptProjectInvitationCommand(Guid InvitationId) : ICommand<Guid>;

/// <summary>Joins the project. Returns the project id.</summary>
public sealed class AcceptProjectInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AcceptProjectInvitationCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(AcceptProjectInvitationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await LoadForInviteeAsync(db, command.InvitationId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.InvitationNotFound;

        var inviterId = access.Project.Invitations.FirstOrDefault(i => i.Id == command.InvitationId)?.InvitedById;
        if (inviterId is { } inviter && await db.IsBlockedBetweenAsync(userId, inviter, cancellationToken))
            return UserBlockErrors.Blocked;

        var accepted = access.Project.Accept(command.InvitationId, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (accepted.IsFailure)
            return accepted.Error;

        await db.SaveChangesAsync(cancellationToken);
        return access.Project.Id;
    }

    internal static async Task<ProjectAccess?> LoadForInviteeAsync(
        IApplicationDbContext db, Guid invitationId, Guid userId, CancellationToken cancellationToken)
    {
        var projectId = await db.ProjectInvitations
            .Where(i => i.Id == invitationId && i.InviteeId == userId)
            .Select(i => (Guid?)i.ProjectId)
            .FirstOrDefaultAsync(cancellationToken);

        return projectId is null
            ? null
            : await db.LoadProjectAsync(projectId.Value, userId, cancellationToken, invitations: i => i.Id == invitationId);
    }
}

public sealed record DeclineProjectInvitationCommand(Guid InvitationId) : ICommand;

public sealed class DeclineProjectInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<DeclineProjectInvitationCommand>
{
    public async ValueTask<Result> Handle(DeclineProjectInvitationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await AcceptProjectInvitationCommandHandler.LoadForInviteeAsync(db, command.InvitationId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.InvitationNotFound;

        var declined = access.Project.Decline(command.InvitationId, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (declined.IsFailure)
            return declined.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
