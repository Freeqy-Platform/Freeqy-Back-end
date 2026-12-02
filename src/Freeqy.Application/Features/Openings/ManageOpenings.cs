using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;

namespace Freeqy.Application.Features.Openings;

// ---------- Create ----------

/// <summary>
/// Project Owner/Lead (or the owning team's Owner/Admins) or team Owner/Admin open a role for exactly one of
/// <paramref name="ProjectId"/> and <paramref name="TeamId"/>.
/// </summary>
public sealed record CreateOpeningCommand(
    Guid? ProjectId,
    Guid? TeamId,
    string Title,
    string? Description,
    int Seats,
    IReadOnlyCollection<Guid> SkillIds,
    DateTimeOffset? ClosesAt) : ICommand<Guid>, IOpeningInput;

internal sealed class CreateOpeningCommandValidator : OpeningInputValidator<CreateOpeningCommand>
{
    public CreateOpeningCommandValidator() =>
        RuleFor(x => x)
            .Must(x => x.ProjectId is not null ^ x.TeamId is not null)
            .WithMessage("An opening belongs to a project or a team.")
            .OverridePropertyName("Host");
}

public sealed class CreateOpeningCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CreateOpeningCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateOpeningCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var (host, notFound) = await db.LoadHostAsync(command.ProjectId, command.TeamId, userId, cancellationToken);
        if (host is null)
            return notFound;

        if (host.Guard(userId, notFound) is { } denied)
            return denied;

        var details = command.ToDetails();
        var created = host.ProjectId is { } projectId
            ? Opening.ForProject(projectId, host.Scope, userId, details, now)
            : Opening.ForTeam(host.TeamId!.Value, host.Scope, userId, details, now);
        if (created.IsFailure)
            return created.Error;

        if (await db.ActiveCountAsync(host.ProjectId, host.TeamId, cancellationToken) >= Opening.MaxActivePerHost)
            return OpeningErrors.TooManyActive;

        if (await db.CheckSkillsAsync(details, null, cancellationToken) is { } badSkills)
            return badSkills;

        db.Openings.Add(created.Value);
        await db.SaveChangesAsync(cancellationToken);
        return created.Value.Id;
    }
}

// ---------- Update ----------

/// <summary>A manager replaces the details. Seats can't go below the filled ones; changing them reopens or fills the opening.</summary>
public sealed record UpdateOpeningCommand(
    Guid OpeningId,
    string Title,
    string? Description,
    int Seats,
    IReadOnlyCollection<Guid> SkillIds,
    DateTimeOffset? ClosesAt) : ICommand, IOpeningInput;

internal sealed class UpdateOpeningCommandValidator : OpeningInputValidator<UpdateOpeningCommand>;

public sealed class UpdateOpeningCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<UpdateOpeningCommand>
{
    public async ValueTask<Result> Handle(UpdateOpeningCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadOpeningAsync(command.OpeningId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.NotFound;

        if (host.Guard(userId, OpeningErrors.NotFound) is { } denied)
            return denied;

        var details = command.ToDetails();
        var updated = opening.Update(host.Scope, userId, details, timeProvider.GetUtcNow().UtcDateTime);
        if (updated.IsFailure)
            return updated.Error;

        if (await db.CheckSkillsAsync(details, opening, cancellationToken) is { } badSkills)
            return badSkills;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Close / reopen ----------

/// <summary>A manager closes the opening; its pending requests are rejected.</summary>
public sealed record CloseOpeningCommand(Guid OpeningId) : ICommand;

public sealed class CloseOpeningCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CloseOpeningCommand>
{
    public async ValueTask<Result> Handle(CloseOpeningCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadOpeningAsync(command.OpeningId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.NotFound;

        if (host.Guard(userId, OpeningErrors.NotFound) is { } denied)
            return denied;

        var closed = opening.Close(host.Scope, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (closed.IsFailure)
            return closed.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>A manager opens a closed opening again (Filled when no seat is left).</summary>
public sealed record ReopenOpeningCommand(Guid OpeningId) : ICommand;

public sealed class ReopenOpeningCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<ReopenOpeningCommand>
{
    public async ValueTask<Result> Handle(ReopenOpeningCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadOpeningAsync(command.OpeningId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.NotFound;

        if (host.Guard(userId, OpeningErrors.NotFound) is { } denied)
            return denied;

        var reopened = opening.Reopen(host.Scope, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (reopened.IsFailure)
            return reopened.Error;

        // The reopened opening itself isn't counted yet (it is still Closed in the database)
        if (await db.ActiveCountAsync(opening.ProjectId, opening.TeamId, cancellationToken) >= Opening.MaxActivePerHost)
            return OpeningErrors.TooManyActive;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
