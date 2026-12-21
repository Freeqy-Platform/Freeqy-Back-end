using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Account;
using Freeqy.Domain.Common;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.Features.Teams;

// ---------- Change role ----------

/// <summary>Owner only: makes a member Admin or Member.</summary>
public sealed record ChangeTeamMemberRoleCommand(Guid TeamId, Guid UserId, TeamRole Role) : ICommand;

internal sealed class ChangeTeamMemberRoleCommandValidator : AbstractValidator<ChangeTeamMemberRoleCommand>
{
    public ChangeTeamMemberRoleCommandValidator() => RuleFor(x => x.Role).IsInEnum();
}

public sealed class ChangeTeamMemberRoleCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ChangeTeamMemberRoleCommand>
{
    public async ValueTask<Result> Handle(ChangeTeamMemberRoleCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        var changed = team.ChangeRole(actorId, command.UserId, command.Role);
        if (changed.IsFailure)
            return changed.Error.HideFrom(team, actorId);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Transfer ownership ----------

/// <summary>Owner only: hands the team to another member. The old owner stays on as Admin.</summary>
public sealed record TransferTeamOwnershipCommand(Guid TeamId, Guid NewOwnerId) : ICommand;

public sealed class TransferTeamOwnershipCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<TransferTeamOwnershipCommand>
{
    public async ValueTask<Result> Handle(TransferTeamOwnershipCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        if (team.OwnerId == actorId && command.NewOwnerId != actorId && team.IsMember(command.NewOwnerId) &&
            await db.OwnedCountAsync(command.NewOwnerId, cancellationToken) >= Team.MaxOwnedTeamsPerUser)
            return TeamErrors.TooManyOwnedTeams;

        // A member waiting for deletion can't become an owner (the deletion would be cancelled for it)
        if (team.OwnerId == actorId && team.IsMember(command.NewOwnerId) &&
            await db.IsDeletionPendingAsync(command.NewOwnerId, cancellationToken))
            return Freeqy.Domain.Users.UserErrors.DeletionPending;

        var transferred = team.TransferOwnership(actorId, command.NewOwnerId);
        if (transferred.IsFailure)
            return transferred.Error.HideFrom(team, actorId);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Remove / leave ----------

/// <summary>The owner removes anyone; admins remove plain members. Removing yourself is leaving.</summary>
public sealed record RemoveTeamMemberCommand(Guid TeamId, Guid UserId) : ICommand;

public sealed class RemoveTeamMemberCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<RemoveTeamMemberCommand>
{
    public async ValueTask<Result> Handle(RemoveTeamMemberCommand command, CancellationToken cancellationToken)
    {
        var actorId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        var removed = team.RemoveMember(actorId, command.UserId);
        if (removed.IsFailure)
            return removed.Error.HideFrom(team, actorId);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

public sealed record LeaveTeamCommand(Guid TeamId) : ICommand;

public sealed class LeaveTeamCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<LeaveTeamCommand>
{
    public async ValueTask<Result> Handle(LeaveTeamCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken);
        if (team is null || !team.IsVisibleTo(userId))
            return TeamErrors.NotFound;

        var left = team.Leave(userId);
        if (left.IsFailure)
            return left.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
