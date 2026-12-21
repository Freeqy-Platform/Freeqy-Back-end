using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Account;
using Freeqy.Domain.Common;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Teams;

// ---------- Create ----------

/// <summary>Creates a team with the caller as its Owner.</summary>
public sealed record CreateTeamCommand(string Name, string? Description, TeamVisibility Visibility) : ICommand<Guid>;

internal sealed class CreateTeamCommandValidator : AbstractValidator<CreateTeamCommand>
{
    public CreateTeamCommandValidator() => this.TeamDetails(x => x.Name, x => x.Description, x => x.Visibility);
}

public sealed class CreateTeamCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CreateTeamCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateTeamCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        if (await db.IsDeletionPendingAsync(userId, cancellationToken))
            return Freeqy.Domain.Users.UserErrors.DeletionPending;

        if (await db.OwnedCountAsync(userId, cancellationToken) >= Team.MaxOwnedTeamsPerUser)
            return TeamErrors.TooManyOwnedTeams;

        if (await db.MembershipCountAsync(userId, cancellationToken) >= Team.MaxMembershipsPerUser)
            return TeamErrors.TooManyMemberships;

        if (await db.TeamNameTakenAsync(command.Name, exceptId: null, cancellationToken))
            return TeamErrors.DuplicateName;

        var team = Team.Create(command.Name, command.Description, command.Visibility, userId, timeProvider.GetUtcNow().UtcDateTime);
        db.Teams.Add(team);
        await db.SaveChangesAsync(cancellationToken);

        return team.Id;
    }
}

// ---------- Update ----------

/// <summary>Owner or Admin: edits the name, description and visibility.</summary>
public sealed record UpdateTeamCommand(Guid TeamId, string Name, string? Description, TeamVisibility Visibility) : ICommand;

internal sealed class UpdateTeamCommandValidator : AbstractValidator<UpdateTeamCommand>
{
    public UpdateTeamCommandValidator() => this.TeamDetails(x => x.Name, x => x.Description, x => x.Visibility);
}

public sealed class UpdateTeamCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateTeamCommand>
{
    public async ValueTask<Result> Handle(UpdateTeamCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        if (!team.CanManage(userId))
            return TeamErrors.NotAllowed.HideFrom(team, userId);

        if (await db.TeamNameTakenAsync(command.Name, exceptId: team.Id, cancellationToken))
            return TeamErrors.DuplicateName;

        var updated = team.Update(userId, command.Name, command.Description, command.Visibility);
        if (updated.IsFailure)
            return updated.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Delete ----------

/// <summary>
/// Owner only, and only once the team owns no live projects. The team is soft-deleted; memberships and
/// invitations are removed.
/// </summary>
public sealed record DeleteTeamCommand(Guid TeamId) : ICommand;

public sealed class DeleteTeamCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteTeamCommand>
{
    public async ValueTask<Result> Handle(DeleteTeamCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var team = await db.LoadTeamAsync(command.TeamId, cancellationToken, invitations: _ => true);
        if (team is null)
            return TeamErrors.NotFound;

        var allowed = team.Delete(userId);
        if (allowed.IsFailure)
            return allowed.Error.HideFrom(team, userId);

        // Live projects must be deleted or moved first, so no project is left without an owner
        if (await db.Projects.AnyAsync(p => p.OwnerTeamId == team.Id, cancellationToken))
            return TeamErrors.HasProjects;

        // Members and invitations are loaded, so EF deletes them with the team (which itself is only marked deleted)
        db.Teams.Remove(team);
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
