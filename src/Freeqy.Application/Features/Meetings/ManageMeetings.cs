using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeqy.Application.Features.Meetings;

// ---------- Schedule ----------

/// <summary>
/// Project Owner/Lead (or the owning team's Owner/Admins) or team Owner/Admin schedule a meeting for exactly one of
/// <paramref name="ProjectId"/> and <paramref name="TeamId"/>. AttendeeIds null invites every member.
/// </summary>
public sealed record ScheduleMeetingCommand(
    Guid? ProjectId,
    Guid? TeamId,
    string Title,
    string? Description,
    DateTimeOffset StartsAt,
    int DurationMinutes,
    MeetingLocationType LocationType,
    string? Link,
    string? Location,
    IReadOnlyCollection<Guid>? AttendeeIds) : ICommand<Guid>, IMeetingInput;

internal sealed class ScheduleMeetingCommandValidator : MeetingInputValidator<ScheduleMeetingCommand>
{
    public ScheduleMeetingCommandValidator() =>
        RuleFor(x => x)
            .Must(x => x.ProjectId is not null ^ x.TeamId is not null)
            .WithMessage("A meeting belongs to a project or a team.")
            .OverridePropertyName("Host");
}

public sealed class ScheduleMeetingCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<ScheduleMeetingCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(ScheduleMeetingCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var (host, notFound) = command.ProjectId is { } projectId
            ? (await db.LoadProjectHostAsync(projectId, userId, cancellationToken), ProjectErrors.NotFound)
            : (await db.LoadTeamHostAsync(command.TeamId!.Value, cancellationToken), TeamErrors.NotFound);
        if (host is null)
            return notFound;

        if (host.Guard(userId, notFound) is { } denied)
            return denied;

        // A suspended project or team is read-only: no new meetings
        if (host.Suspended is { } suspended)
            return suspended;

        var details = command.ToDetails();
        var scheduled = host.ProjectId is { } id
            ? Meeting.ScheduleForProject(id, host.Scope, userId, details, command.AttendeeIds, now)
            : Meeting.ScheduleForTeam(host.TeamId!.Value, host.Scope, userId, details, command.AttendeeIds, now);
        if (scheduled.IsFailure)
            return scheduled.Error;

        db.Meetings.Add(scheduled.Value);
        await db.SaveChangesAsync(cancellationToken);

        return scheduled.Value.Id;
    }
}

// ---------- Update ----------

/// <summary>
/// The organizer or a manager replaces the details of an upcoming meeting. AttendeeIds null keeps the attendees.
/// Moving the meeting resets the answers.
/// </summary>
public sealed record UpdateMeetingCommand(
    Guid MeetingId,
    string Title,
    string? Description,
    DateTimeOffset StartsAt,
    int DurationMinutes,
    MeetingLocationType LocationType,
    string? Link,
    string? Location,
    IReadOnlyCollection<Guid>? AttendeeIds) : ICommand, IMeetingInput;

internal sealed class UpdateMeetingCommandValidator : MeetingInputValidator<UpdateMeetingCommand>;

public sealed class UpdateMeetingCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<UpdateMeetingCommand>
{
    public async ValueTask<Result> Handle(UpdateMeetingCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMeetingAsync(command.MeetingId, userId, cancellationToken) is not ({ } meeting, { } host))
            return MeetingErrors.NotFound;

        if (host.Guard(userId, MeetingErrors.NotFound) is { } denied)
            return denied;

        if (host.Suspended is { } suspended)
            return suspended;

        var updated = meeting.Update(host.Scope, userId, command.ToDetails(), command.AttendeeIds, timeProvider.GetUtcNow().UtcDateTime);
        if (updated.IsFailure)
            return updated.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Cancel ----------

/// <summary>The organizer or a manager cancels an upcoming meeting. It stays, read-only, with status Cancelled.</summary>
public sealed record CancelMeetingCommand(Guid MeetingId) : ICommand;

public sealed class CancelMeetingCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CancelMeetingCommand>
{
    public async ValueTask<Result> Handle(CancelMeetingCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMeetingAsync(command.MeetingId, userId, cancellationToken) is not ({ } meeting, { } host))
            return MeetingErrors.NotFound;

        if (host.Guard(userId, MeetingErrors.NotFound) is { } denied)
            return denied;

        var cancelled = meeting.Cancel(host.Scope, userId, timeProvider.GetUtcNow().UtcDateTime);
        if (cancelled.IsFailure)
            return cancelled.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- RSVP ----------

/// <summary>An attendee answers Accepted, Declined or Tentative until the meeting starts.</summary>
public sealed record RespondToMeetingCommand(Guid MeetingId, RsvpStatus Response) : ICommand;

internal sealed class RespondToMeetingCommandValidator : AbstractValidator<RespondToMeetingCommand>
{
    public RespondToMeetingCommandValidator() =>
        RuleFor(x => x.Response).IsInEnum().NotEqual(RsvpStatus.Pending).WithMessage("Answer Accepted, Declined or Tentative.");
}

public sealed class RespondToMeetingCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<RespondToMeetingCommand>
{
    public async ValueTask<Result> Handle(RespondToMeetingCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMeetingAsync(command.MeetingId, userId, cancellationToken) is not ({ } meeting, { } host))
            return MeetingErrors.NotFound;

        if (host.Guard(userId, MeetingErrors.NotFound) is { } denied)
            return denied;

        var answered = meeting.Respond(userId, command.Response, timeProvider.GetUtcNow().UtcDateTime);
        if (answered.IsFailure)
            return answered.Error;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Reminders ----------

/// <summary>
/// Marks meetings starting within <see cref="MeetingOptions.ReminderMinutesBefore"/> as reminded; the raised
/// <see cref="MeetingReminderDue"/> events send the notifications. Run by the reminder job. Returns how many meetings.
/// </summary>
public sealed record SendMeetingRemindersCommand : ICommand<int>;

public sealed class SendMeetingRemindersCommandHandler(IApplicationDbContext db, TimeProvider timeProvider, IOptions<MeetingOptions> options)
    : ICommandHandler<SendMeetingRemindersCommand, int>
{
    public async ValueTask<Result<int>> Handle(SendMeetingRemindersCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lead = TimeSpan.FromMinutes(Math.Max(1, options.Value.ReminderMinutesBefore));
        var until = now + lead;

        var due = await db.Meetings
            .Include(m => m.Attendees)
            .Where(m => m.Status == MeetingStatus.Scheduled && m.ReminderSentAt == null && m.StartsAt > now && m.StartsAt <= until)
            .ToListAsync(cancellationToken);

        var sent = due.Count(m => m.SendReminderIfDue(now, lead));
        if (sent > 0)
            await db.SaveChangesAsync(cancellationToken);

        return sent;
    }
}
