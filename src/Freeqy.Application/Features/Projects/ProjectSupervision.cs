using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Moderation;
using Freeqy.Application.Features.Notifications;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Projects;

/// <summary>A pending supervisor invitation. <paramref name="Email"/> is shown to project managers and to the invitee.</summary>
public sealed record SupervisorInvitationResponse(
    Guid Id, Guid ProjectId, string ProjectName, string Email, Guid InvitedById, string InvitedByName, DateTime CreatedAt, DateTime ExpiresAt);

/// <param name="PendingInvitations">Only for project managers; empty for everyone else.</param>
public sealed record ProjectSupervisorsResponse(
    IReadOnlyList<ProjectSupervisorResponse> Supervisors, IReadOnlyList<SupervisorInvitationResponse> PendingInvitations);

// ---------- Project side ----------

/// <summary>
/// Project managers invite someone by email to supervise the project, whether or not that email has an account yet.
/// An email goes out with a link; existing users also get a notification.
/// </summary>
public sealed record InviteSupervisorCommand(Guid ProjectId, string Email) : ICommand<Guid>;

internal sealed class InviteSupervisorCommandValidator : AbstractValidator<InviteSupervisorCommand>
{
    public InviteSupervisorCommandValidator() =>
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(SupervisorInvitation.EmailMaxLength);
}

public sealed class InviteSupervisorCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<InviteSupervisorCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(InviteSupervisorCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var access = await db.LoadProjectAsync(command.ProjectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        if (!access.Actor.CanManage)
            return ProjectErrors.NotAllowed.HideFrom(access);

        var normalized = SupervisorInvitation.Normalize(command.Email);
        var existing = await db.Users.Where(u => u.NormalizedEmail == normalized).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken);
        if (existing is { } existingId)
        {
            var actor = access.Project.ActorFor(existingId, access.Team);
            if (actor.Role is not null)
                return ProjectErrors.AlreadyMember;
            if (actor.IsSupervisor)
                return ProjectErrors.AlreadySupervisor;
            if (await db.IsBlockedBetweenAsync(userId, existingId, cancellationToken))
                return UserBlockErrors.Blocked;
        }

        await db.LoadPendingSupervisorInvitationsAsync(command.ProjectId, now, cancellationToken);
        var invited = access.Project.InviteSupervisor(access.Actor, command.Email, normalized, now);
        if (invited.IsFailure)
            return invited.Error;

        await db.SaveChangesAsync(cancellationToken);
        return invited.Value.Id;
    }
}

public sealed record CancelSupervisorInvitationCommand(Guid ProjectId, Guid InvitationId) : ICommand;

public sealed class CancelSupervisorInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CancelSupervisorInvitationCommand>
{
    public async ValueTask<Result> Handle(CancelSupervisorInvitationCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        await db.LoadPendingSupervisorInvitationsAsync(command.ProjectId, now, cancellationToken);
        var cancelled = access.Project.CancelSupervisorInvitation(access.Actor, command.InvitationId, now);
        if (cancelled.IsFailure)
            return cancelled.Error.HideFrom(access);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Anyone who can see the project sees its supervisors; managers also see the pending invitations.</summary>
public sealed record ListProjectSupervisorsQuery(Guid ProjectId) : IQuery<ProjectSupervisorsResponse>;

public sealed class ListProjectSupervisorsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListProjectSupervisorsQuery, ProjectSupervisorsResponse>
{
    public async ValueTask<Result<ProjectSupervisorsResponse>> Handle(ListProjectSupervisorsQuery query, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(query.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null || !access.Project.IsVisibleTo(access.Actor))
            return ProjectErrors.NotFound;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        IReadOnlyList<SupervisorInvitationResponse> pending = access.Actor.CanManage
            ? await db.SupervisorInvitations
                .Where(i => i.ProjectId == query.ProjectId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
                .ToSupervisorInvitationResponses(db)
                .ToListAsync(cancellationToken)
            : [];

        return new ProjectSupervisorsResponse(await db.SupervisorsAsync(query.ProjectId, cancellationToken), pending);
    }
}

/// <summary>Managers remove a supervisor; a supervisor passes their own id to leave.</summary>
public sealed record RemoveSupervisorCommand(Guid ProjectId, Guid UserId) : ICommand;

public sealed class RemoveSupervisorCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<RemoveSupervisorCommand>
{
    public async ValueTask<Result> Handle(RemoveSupervisorCommand command, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(command.ProjectId, currentUser.Id!.Value, cancellationToken);
        if (access is null)
            return ProjectErrors.NotFound;

        var removed = access.Project.RemoveSupervisor(access.Actor, command.UserId);
        if (removed.IsFailure)
            return removed.Error.HideFrom(access);

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Invitee side ----------

/// <summary>Pending supervisor invitations addressed to the caller's confirmed email.</summary>
public sealed record ListMySupervisorInvitationsQuery : IQuery<IReadOnlyList<SupervisorInvitationResponse>>;

public sealed class ListMySupervisorInvitationsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListMySupervisorInvitationsQuery, IReadOnlyList<SupervisorInvitationResponse>>
{
    public async ValueTask<Result<IReadOnlyList<SupervisorInvitationResponse>>> Handle(ListMySupervisorInvitationsQuery query, CancellationToken cancellationToken)
    {
        var me = await db.Users.Where(u => u.Id == currentUser.Id).Select(u => new { u.NormalizedEmail, u.EmailConfirmed }).FirstOrDefaultAsync(cancellationToken);
        if (me is null || !me.EmailConfirmed || me.NormalizedEmail is null)
            return Array.Empty<SupervisorInvitationResponse>();

        var now = timeProvider.GetUtcNow().UtcDateTime;
        return await db.SupervisorInvitations
            .Where(i => i.NormalizedEmail == me.NormalizedEmail && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
            .Where(i => db.Projects.Any(p => p.Id == i.ProjectId))
            .ToSupervisorInvitationResponses(db)
            .ToListAsync(cancellationToken);
    }
}

/// <summary>The invitee (signed in, with the invited email confirmed) accepts and becomes a supervisor.</summary>
public sealed record AcceptSupervisorInvitationCommand(Guid InvitationId) : ICommand;

public sealed class AcceptSupervisorInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<AcceptSupervisorInvitationCommand>
{
    public ValueTask<Result> Handle(AcceptSupervisorInvitationCommand command, CancellationToken cancellationToken) =>
        AcceptAsync(command, cancellationToken);

    // Someone who blocked the inviter (or was blocked by them) can't join through their invitation
    private async ValueTask<Result> AcceptAsync(AcceptSupervisorInvitationCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var inviterId = await db.SupervisorInvitations
            .Where(i => i.Id == command.InvitationId)
            .Select(i => (Guid?)i.InvitedById)
            .FirstOrDefaultAsync(cancellationToken);
        if (inviterId is { } inviter && await db.IsBlockedBetweenAsync(userId, inviter, cancellationToken))
            return UserBlockErrors.Blocked;

        return await db.AnswerSupervisorInvitationAsync(command.InvitationId, userId, timeProvider.GetUtcNow().UtcDateTime,
            (access, email, now) => access.Project.AcceptSupervisorInvitation(command.InvitationId, access.Actor, email, now), cancellationToken);
    }
}

public sealed record DeclineSupervisorInvitationCommand(Guid InvitationId) : ICommand;

public sealed class DeclineSupervisorInvitationCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<DeclineSupervisorInvitationCommand>
{
    public ValueTask<Result> Handle(DeclineSupervisorInvitationCommand command, CancellationToken cancellationToken) =>
        db.AnswerSupervisorInvitationAsync(command.InvitationId, currentUser.Id!.Value, timeProvider.GetUtcNow().UtcDateTime,
            (access, email, now) => access.Project.DeclineSupervisorInvitation(command.InvitationId, email, now), cancellationToken);
}

// ---------- Email and notification ----------

/// <summary>
/// Sends the invitation email (with the link to answer it) and, when the email already has an account, an in-app
/// notification. Failures are logged: the invitation is saved and can be answered from the app.
/// </summary>
public sealed class SupervisorInvitedHandler(
    IApplicationDbContext db,
    IEmailService email,
    NotificationDispatcher dispatcher,
    ILogger<SupervisorInvitedHandler> logger) : Mediator.INotificationHandler<SupervisorInvited>
{
    public async ValueTask Handle(SupervisorInvited e, CancellationToken cancellationToken)
    {
        try
        {
            var project = await db.Projects.Where(p => p.Id == e.ProjectId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken) ?? "a project";
            var inviter = await db.Users.Where(u => u.Id == e.InvitedById).Select(u => u.FirstName + " " + u.LastName).FirstOrDefaultAsync(cancellationToken) ?? "Someone";

            await email.SendSupervisorInvitationAsync(e.Email, inviter.Trim(), project, e.InvitationId, cancellationToken);

            var normalized = SupervisorInvitation.Normalize(e.Email);
            var invitee = await db.Users.Where(u => u.NormalizedEmail == normalized && u.EmailConfirmed).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken);
            if (invitee is { } inviteeId)
                await dispatcher.SendAsync([inviteeId], new NotificationContent(
                    NotificationType.SupervisorInvitationReceived, "Supervisor invitation",
                    $"{inviter.Trim()} invited you to supervise the project {project}.",
                    ActorId: e.InvitedById, ProjectId: e.ProjectId, InvitationId: e.InvitationId), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sending the supervisor invitation {InvitationId} failed", e.InvitationId);
        }
    }
}

internal static class SupervisorQueries
{
    public static Task LoadPendingSupervisorInvitationsAsync(this IApplicationDbContext db, Guid projectId, DateTime now, CancellationToken cancellationToken) =>
        db.SupervisorInvitations
            .Where(i => i.ProjectId == projectId && i.Status == InvitationStatus.Pending && i.ExpiresAt > now)
            .LoadAsync(cancellationToken);

    public static IQueryable<SupervisorInvitationResponse> ToSupervisorInvitationResponses(this IQueryable<SupervisorInvitation> invitations, IApplicationDbContext db) =>
        from i in invitations
        join p in db.Projects on i.ProjectId equals p.Id
        join u in db.Users on i.InvitedById equals u.Id
        orderby i.CreatedAt
        select new SupervisorInvitationResponse(i.Id, i.ProjectId, p.Name, i.Email, u.Id, u.FirstName + " " + u.LastName, i.CreatedAt, i.ExpiresAt);

    /// <summary>
    /// Loads the invitation's project for the caller and runs <paramref name="answer"/> with their normalized email.
    /// An invitation for another email reads as not found; an unconfirmed email can't answer.
    /// </summary>
    public static async ValueTask<Result> AnswerSupervisorInvitationAsync(
        this IApplicationDbContext db,
        Guid invitationId,
        Guid userId,
        DateTime now,
        Func<ProjectAccess, string, DateTime, Result> answer,
        CancellationToken cancellationToken)
    {
        var me = await db.Users.Where(u => u.Id == userId).Select(u => new { u.NormalizedEmail, u.EmailConfirmed }).FirstOrDefaultAsync(cancellationToken);
        var invitation = await db.SupervisorInvitations.FirstOrDefaultAsync(i => i.Id == invitationId, cancellationToken);
        if (me?.NormalizedEmail is null || invitation is null || invitation.NormalizedEmail != me.NormalizedEmail)
            return ProjectErrors.InvitationNotFound;

        if (!me.EmailConfirmed)
            return ProjectErrors.EmailNotConfirmed;

        var access = await db.LoadProjectAsync(invitation.ProjectId, userId, cancellationToken);
        if (access is null)
            return ProjectErrors.InvitationNotFound;

        var answered = answer(access, me.NormalizedEmail, now);
        if (answered.IsFailure)
            return answered;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
