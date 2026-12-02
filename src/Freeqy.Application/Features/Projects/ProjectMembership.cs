using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;

namespace Freeqy.Application.Features.Projects;

// ---------- Change role ----------

/// <summary>Owner only: makes a member Lead or Member.</summary>
public sealed record ChangeProjectMemberRoleCommand(Guid ProjectId, Guid UserId, ProjectRole Role) : ICommand;

internal sealed class ChangeProjectMemberRoleCommandValidator : AbstractValidator<ChangeProjectMemberRoleCommand>
{
    public ChangeProjectMemberRoleCommandValidator() => RuleFor(x => x.Role).IsInEnum();
}

public sealed class ChangeProjectMemberRoleCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<ChangeProjectMemberRoleCommand>
{
    public async ValueTask<Result> Handle(ChangeProjectMemberRoleCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var changed = access.Project.ChangeRole(access.Actor, command.UserId, command.Role);
        if (changed.IsFailure)
            return changed.Error.HideFrom(access);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Remove / leave ----------

/// <summary>The owner removes anyone but the owning user; leads remove plain members. Removing yourself is leaving.</summary>
public sealed record RemoveProjectMemberCommand(Guid ProjectId, Guid UserId) : ICommand;

public sealed class RemoveProjectMemberCommandHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : ICommandHandler<RemoveProjectMemberCommand>
{
    public async ValueTask<Result> Handle(RemoveProjectMemberCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var removed = access.Project.RemoveMember(access.Actor, command.UserId);
        if (removed.IsFailure)
            return removed.Error.HideFrom(access);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

public sealed record LeaveProjectCommand(Guid ProjectId) : ICommand;

public sealed class LeaveProjectCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<LeaveProjectCommand>
{
    public async ValueTask<Result> Handle(LeaveProjectCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var access = await db.LoadProjectAsync(command.ProjectId, userId, cancellationToken);
        if (access is null || !access.Project.IsVisibleTo(access.Actor))
            return ProjectErrors.NotFound;

        var left = access.Project.Leave(userId);
        if (left.IsFailure)
            return left.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
