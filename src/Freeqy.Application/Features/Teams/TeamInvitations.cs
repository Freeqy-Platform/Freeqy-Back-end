using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Teams;

// ---------- Invite ----------

/// <summary>Owner or Admin invites a user. Only the Owner can invite someone as Admin. Invitations expire after 14 days. Users blocked either way with the inviter can't be invited (403).</summary>
public sealed record InviteToTeamCommand(Guid TeamId, Guid UserId, TeamRole Role = TeamRole.Member) : ICommand<Guid>;

internal sealed class InviteToTeamCommandValidator : AbstractValidator<InviteToTeamCommand>
{
    public InviteToTeamCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Role).IsInEnum();
    }
}

public sealed class InviteToTeamCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<InviteToTeamCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(InviteToTeamCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken,
            invitations: i => i.InviteeId == command.UserId && i.Status == InvitationStatus.Pending);
        if (team is null)
            return TeamErrors.NotFound;

        if (!team.CanManage(actorId))
            return TeamErrors.NotAllowed.HideFrom(team, actorId);

        var inviteeExists = await db.Users.AnyAsync(
            u => u.Id == command.UserId && u.EmailConfirmed && u.BlockedAt == null, cancellationToken);
        if (!inviteeExists)
            return TeamErrors.InviteeNotFound;

        if (await db.IsBlockedBetweenAsync(actorId, command.UserId, cancellationToken))
            return UserBlockErrors.Blocked;

        var invitation = team.Invite(actorId, command.UserId, command.Role, now);
        if (invitation.IsFailure)
            return invitation.Error;

        await db.SaveChangesAsync(cancellationToken);
        return invitation.Value.Id;
    }
}

// ---------- Cancel ----------

public sealed record CancelTeamInvitationCommand(Guid TeamId, Guid InvitationId) : ICommand;

public sealed class CancelTeamInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CancelTeamInvitationCommand>
{
    public async ValueTask<Result> Handle(CancelTeamInvitationCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken, invitations: i => i.Id == command.InvitationId);
        if (team is null)
            return TeamErrors.NotFound;

        var cancelled = team.CancelInvitation(actorId, command.InvitationId, timeProvider.GetUtcNow().UtcDateTime);
        if (cancelled.IsFailure)
            return cancelled.Error.HideFrom(team, actorId);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Team's pending invitations ----------

/// <summary>Owner or Admin: invitations still waiting for an answer.</summary>
public sealed record ListTeamInvitationsQuery(Guid TeamId) : IQuery<IReadOnlyList<TeamInvitationResponse>>;

public sealed class ListTeamInvitationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListTeamInvitationsQuery, IReadOnlyList<TeamInvitationResponse>>
{
    public async ValueTask<Result<IReadOnlyList<TeamInvitationResponse>>> Handle(ListTeamInvitationsQuery query, CancellationToken cancellationToken)
    {
        var actorId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(query.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        if (!team.CanManage(actorId))
            return TeamErrors.NotAllowed.HideFrom(team, actorId);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        return await db.TeamInvitations
            .Where(i => i.TeamId == team.Id && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
            .ToResponses(db)
            .ToListAsync(cancellationToken);
    }
}

// ---------- My invitations ----------

/// <summary>The caller's pending, unexpired invitations.</summary>
public sealed record ListMyTeamInvitationsQuery : IQuery<IReadOnlyList<TeamInvitationResponse>>;

public sealed class ListMyTeamInvitationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListMyTeamInvitationsQuery, IReadOnlyList<TeamInvitationResponse>>
{
    public async ValueTask<Result<IReadOnlyList<TeamInvitationResponse>>> Handle(ListMyTeamInvitationsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        return await db.TeamInvitations
            .Where(i => i.InviteeId == userId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
            .ToResponses(db)
            .ToListAsync(cancellationToken);
    }
}

// ---------- Accept / decline ----------

public sealed record AcceptTeamInvitationCommand(Guid InvitationId) : ICommand<Guid>;

/// <summary>Joins the team. Returns the team id.</summary>
public sealed class AcceptTeamInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AcceptTeamInvitationCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(AcceptTeamInvitationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        var teamId = await InvitationTeamAsync(db, command.InvitationId, userId, cancellationToken);
        var team = teamId is null
            ? null
            : await db.LoadTeamAsync(teamId.Value, cancellationToken, invitations: i => i.Id == command.InvitationId);
        if (team is null)
            return TeamErrors.InvitationNotFound;

        var inviterId = team.Invitations.FirstOrDefault(i => i.Id == command.InvitationId)?.InvitedById;
        if (inviterId is { } inviter && await db.IsBlockedBetweenAsync(userId, inviter, cancellationToken))
            return UserBlockErrors.Blocked;

        if (await db.MembershipCountAsync(userId, cancellationToken) >= Team.MaxMembershipsPerUser)
            return TeamErrors.TooManyMemberships;

        var accepted = team.Accept(command.InvitationId, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (accepted.IsFailure)
            return accepted.Error;

        await db.SaveChangesAsync(cancellationToken);
        return team.Id;
    }

    internal static Task<Guid?> InvitationTeamAsync(IApplicationDbContext db, Guid invitationId, Guid userId, CancellationToken cancellationToken) =>
        db.TeamInvitations
            .Where(i => i.Id == invitationId && i.InviteeId == userId)
            .Select(i => (Guid?)i.TeamId)
            .FirstOrDefaultAsync(cancellationToken);
}

public sealed record DeclineTeamInvitationCommand(Guid InvitationId) : ICommand;

public sealed class DeclineTeamInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<DeclineTeamInvitationCommand>
{
    public async ValueTask<Result> Handle(DeclineTeamInvitationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        var teamId = await AcceptTeamInvitationCommandHandler.InvitationTeamAsync(db, command.InvitationId, userId, cancellationToken);
        var team = teamId is null
            ? null
            : await db.LoadTeamAsync(teamId.Value, cancellationToken, invitations: i => i.Id == command.InvitationId);
        if (team is null)
            return TeamErrors.InvitationNotFound;

        var declined = team.Decline(command.InvitationId, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (declined.IsFailure)
            return declined.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
