using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.Features.Openings;

// ---------- Apply ----------

/// <summary>
/// The caller asks to fill an opening of a project or team they can see and aren't in. The member limits are
/// checked now and again on acceptance. 403 when the caller and any manager of the host are blocked either way.
/// Returns the request id.
/// </summary>
public sealed record ApplyToOpeningCommand(Guid OpeningId, string? Message) : ICommand<Guid>;

internal sealed class ApplyToOpeningCommandValidator : AbstractValidator<ApplyToOpeningCommand>
{
    public ApplyToOpeningCommandValidator() => RuleFor(x => x.Message).MaximumLength(Opening.MessageMaxLength);
}

public sealed class ApplyToOpeningCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<ApplyToOpeningCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(ApplyToOpeningCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadOpeningAsync(command.OpeningId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.NotFound;

        if (host.Guard(userId, OpeningErrors.NotFound) is { } denied)
            return denied;

        // Blocked either way with any manager of the host: they'd be the ones answering
        if ((await db.BlockedAmongAsync(userId, host.Scope.Managers.ToList(), cancellationToken)).Count > 0)
            return UserBlockErrors.Blocked;

        var applied = opening.Apply(host.Scope, userId, command.Message, timeProvider.GetUtcNow().UtcDateTime);
        if (applied.IsFailure)
            return applied.Error;

        if (host.Team is not null && await db.MembershipCountAsync(userId, cancellationToken) >= Team.MaxMembershipsPerUser)
            return TeamErrors.TooManyMemberships;

        await db.SaveChangesAsync(cancellationToken);
        return applied.Value.Id;
    }
}

// ---------- Withdraw ----------

/// <summary>The applicant takes back a pending request. Nobody is notified.</summary>
public sealed record WithdrawJoinRequestCommand(Guid RequestId) : ICommand;

public sealed class WithdrawJoinRequestCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<WithdrawJoinRequestCommand>
{
    public async ValueTask<Result> Handle(WithdrawJoinRequestCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        // Only the applicant gets this far; everyone else sees "not found"
        if (await db.LoadOpeningOfRequestAsync(command.RequestId, userId, cancellationToken) is not ({ } opening, _) ||
            opening.Requests.All(r => r.Id != command.RequestId || r.ApplicantId != userId))
            return OpeningErrors.RequestNotFound;

        var withdrawn = opening.Withdraw(command.RequestId, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (withdrawn.IsFailure)
            return withdrawn.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Accept ----------

/// <summary>
/// A manager accepts a pending request: the applicant joins the project or team as Member, which raises the usual
/// join event (with the request id). Taking the last seat fills the opening and rejects its other pending requests.
/// </summary>
public sealed record AcceptJoinRequestCommand(Guid RequestId) : ICommand;

public sealed class AcceptJoinRequestCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AcceptJoinRequestCommand>
{
    public async ValueTask<Result> Handle(AcceptJoinRequestCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (await db.LoadOpeningOfRequestAsync(command.RequestId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.RequestNotFound;

        if (host.Guard(userId, OpeningErrors.RequestNotFound) is { } denied)
            return denied;

        // Checked before accepting, so nothing changes on the tracked opening when it is refused
        if (opening.Requests.FirstOrDefault(r => r.Id == command.RequestId) is { } request &&
            await db.IsBlockedBetweenAsync(userId, request.ApplicantId, cancellationToken))
            return UserBlockErrors.Blocked;

        var accepted = opening.Accept(host.Scope, userId, command.RequestId, now);
        if (accepted.IsFailure)
            return accepted.Error;

        var applicantId = accepted.Value.ApplicantId;

        Result joined;
        if (host.Team is { } team)
        {
            if (await db.MembershipCountAsync(applicantId, cancellationToken) >= Team.MaxMembershipsPerUser)
                return TeamErrors.TooManyMemberships;

            joined = team.AddMemberFromRequest(userId, applicantId, command.RequestId, now);
        }
        else
        {
            joined = host.Project!.Project.AddMemberFromRequest(host.Project.Actor, applicantId, command.RequestId, now);
        }

        // Nothing is saved on failure, so the opening's changes above are dropped with the request
        if (joined.IsFailure)
            return joined.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Reject ----------

/// <summary>A manager rejects a pending request, optionally with a reason the applicant sees.</summary>
public sealed record RejectJoinRequestCommand(Guid RequestId, string? Reason) : ICommand;

internal sealed class RejectJoinRequestCommandValidator : AbstractValidator<RejectJoinRequestCommand>
{
    public RejectJoinRequestCommandValidator() => RuleFor(x => x.Reason).MaximumLength(Opening.ReasonMaxLength);
}

public sealed class RejectJoinRequestCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<RejectJoinRequestCommand>
{
    public async ValueTask<Result> Handle(RejectJoinRequestCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadOpeningOfRequestAsync(command.RequestId, userId, cancellationToken) is not ({ } opening, { } host))
            return OpeningErrors.RequestNotFound;

        if (host.Guard(userId, OpeningErrors.RequestNotFound) is { } denied)
            return denied;

        var rejected = opening.Reject(host.Scope, userId, command.RequestId, command.Reason, timeProvider.GetUtcNow().UtcDateTime);
        if (rejected.IsFailure)
            return rejected.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
