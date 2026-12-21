using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Admin;

/// <summary>Admin: lifts a project's suspension (it was suspended by resolving a report). Idempotent.</summary>
public sealed record UnsuspendProjectCommand(Guid ProjectId) : ICommand;

public sealed class UnsuspendProjectCommandHandler(IApplicationDbContext db) : ICommandHandler<UnsuspendProjectCommand>
{
    public async ValueTask<Result> Handle(UnsuspendProjectCommand command, CancellationToken cancellationToken)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == command.ProjectId, cancellationToken);
        if (project is null)
            return ProjectErrors.NotFound;

        project.Unsuspend();
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Admin: lifts a team's suspension. Idempotent.</summary>
public sealed record UnsuspendTeamCommand(Guid TeamId) : ICommand;

public sealed class UnsuspendTeamCommandHandler(IApplicationDbContext db) : ICommandHandler<UnsuspendTeamCommand>
{
    public async ValueTask<Result> Handle(UnsuspendTeamCommand command, CancellationToken cancellationToken)
    {
        var team = await db.Teams.FirstOrDefaultAsync(t => t.Id == command.TeamId, cancellationToken);
        if (team is null)
            return TeamErrors.NotFound;

        team.Unsuspend();
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>
/// Admin: lifts a showcase takedown (resolving a Showcase report with RemoveContent). The managers can publish it again.
/// Idempotent. 404 when the project or its showcase doesn't exist.
/// </summary>
public sealed record RestoreShowcaseCommand(Guid ProjectId) : ICommand;

public sealed class RestoreShowcaseCommandHandler(IApplicationDbContext db) : ICommandHandler<RestoreShowcaseCommand>
{
    public async ValueTask<Result> Handle(RestoreShowcaseCommand command, CancellationToken cancellationToken)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == command.ProjectId, cancellationToken))
            return ProjectErrors.NotFound;

        var showcase = await db.ProjectShowcases.FirstOrDefaultAsync(s => s.ProjectId == command.ProjectId, cancellationToken);
        if (showcase is null)
            return ShowcaseErrors.NotFound;

        showcase.Restore();
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
