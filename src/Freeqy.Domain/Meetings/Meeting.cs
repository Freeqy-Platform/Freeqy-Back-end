using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Domain.Meetings;

public enum MeetingLocationType
{
    /// <summary>Held on a call; <see cref="Meeting.Link"/> is required.</summary>
    Online = 1,

    /// <summary>Held at a place; <see cref="Meeting.Location"/> is required.</summary>
    InPerson = 2
}

public enum MeetingStatus
{
    Scheduled = 1,

    /// <summary>Kept for history, read-only.</summary>
    Cancelled = 2
}

/// <summary>An attendee's answer. Everyone except the organizer starts at Pending.</summary>
public enum RsvpStatus
{
    Pending = 1,
    Accepted = 2,
    Declined = 3,
    Tentative = 4
}

/// <param name="AttendeeIds">Everyone invited, including the organizer (the dispatcher skips the actor).</param>
public sealed record MeetingScheduled(Guid MeetingId, Guid ScheduledById, IReadOnlyList<Guid> AttendeeIds) : IDomainEvent;

/// <param name="AttendeeIds">Attendees who were already invited before the change.</param>
/// <param name="AddedAttendeeIds">Attendees added by the change (they hear about it as a new meeting).</param>
/// <param name="TimeChanged">The start or the duration changed, so answers were reset to Pending.</param>
public sealed record MeetingUpdated(
    Guid MeetingId, Guid UpdatedById, IReadOnlyList<Guid> AttendeeIds, IReadOnlyList<Guid> AddedAttendeeIds, bool TimeChanged) : IDomainEvent;

public sealed record MeetingCancelled(Guid MeetingId, Guid CancelledById, IReadOnlyList<Guid> AttendeeIds) : IDomainEvent;

/// <param name="AttendeeIds">Attendees who didn't decline.</param>
public sealed record MeetingReminderDue(Guid MeetingId, IReadOnlyList<Guid> AttendeeIds) : IDomainEvent;

/// <summary>
/// The people of the project or team a meeting belongs to: who may see its meetings and who manages them.
/// Built only from <see cref="Project.ActorFor"/> and <see cref="Team.CanManage"/>, so meetings follow the same rules.
/// </summary>
public sealed class MeetingScope
{
    private MeetingScope(IEnumerable<Guid> members, IEnumerable<Guid> managers)
    {
        Members = members.ToHashSet();
        Managers = managers.Where(Members.Contains).ToHashSet();
    }

    /// <summary>Everyone who can see the meetings and be invited to them.</summary>
    public IReadOnlySet<Guid> Members { get; }

    /// <summary>Project Owner/Leads (with the owning team's Owner/Admins), or team Owner/Admins.</summary>
    public IReadOnlySet<Guid> Managers { get; }

    public bool IsMember(Guid userId) => Members.Contains(userId);

    public bool CanManage(Guid userId) => Managers.Contains(userId);

    /// <summary>Project members plus the owning team's Owner and Admins (who act as project Owners).</summary>
    public static MeetingScope ForProject(Project project, Team? owningTeam)
    {
        var candidates = project.Members.Select(m => m.UserId)
            .Concat(owningTeam?.Members.Select(m => m.UserId) ?? [])
            .Distinct()
            .Select(id => project.ActorFor(id, owningTeam))
            .Where(actor => actor.Role is not null)
            .ToList();

        return new MeetingScope(candidates.Select(a => a.UserId), candidates.Where(a => a.CanManage).Select(a => a.UserId));
    }

    public static MeetingScope ForTeam(Team team)
    {
        var members = team.Members.Select(m => m.UserId).ToList();
        return new MeetingScope(members, members.Where(team.CanManage));
    }
}

/// <summary>The editable part of a meeting. <paramref name="StartsAt"/> is UTC.</summary>
public sealed record MeetingDetails(
    string Title,
    string? Description,
    DateTime StartsAt,
    int DurationMinutes,
    MeetingLocationType LocationType,
    string? Link,
    string? Location);

/// <summary>
/// A single (non-recurring) meeting of a project or a team. Rules:
/// <list type="bullet">
/// <item>Managers of the project or team schedule meetings; the organizer (while still a member) or any manager edits and cancels.</item>
/// <item>Attendees are members of the project or team; the organizer always attends. Every member can see the meetings.</item>
/// <item>Only upcoming meetings change: once started or cancelled, a meeting is read-only.</item>
/// <item>Cancelling keeps the meeting with status Cancelled; nothing is hard-deleted.</item>
/// </list>
/// </summary>
public sealed class Meeting : Entity, IAuditable
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 2000;
    public const int LinkMaxLength = 500;
    public const int LocationMaxLength = 300;
    public const int MinDurationMinutes = 15;
    public const int MaxDurationMinutes = 480;
    public const int MaxAttendees = 100;

    private readonly List<MeetingAttendee> _attendees = [];

    private Meeting() { }

    /// <summary>Set for a project meeting.</summary>
    public Guid? ProjectId { get; private set; }

    /// <summary>Set for a team meeting.</summary>
    public Guid? TeamId { get; private set; }

    public Guid OrganizerId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }

    /// <summary>UTC. Clients show it in local time.</summary>
    public DateTime StartsAt { get; private set; }

    public int DurationMinutes { get; private set; }

    /// <summary><see cref="StartsAt"/> plus the duration, stored to query upcoming meetings.</summary>
    public DateTime EndsAt { get; private set; }

    public MeetingLocationType LocationType { get; private set; }
    public string? Link { get; private set; }
    public string? Location { get; private set; }
    public MeetingStatus Status { get; private set; }
    public DateTime? CancelledAt { get; private set; }
    public DateTime? ReminderSentAt { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public IReadOnlyCollection<MeetingAttendee> Attendees => _attendees.AsReadOnly();

    public static Result<Meeting> ScheduleForProject(
        Guid projectId, MeetingScope scope, Guid organizerId, MeetingDetails details, IReadOnlyCollection<Guid>? attendeeIds, DateTime now) =>
        Schedule(projectId, null, scope, organizerId, details, attendeeIds, now);

    public static Result<Meeting> ScheduleForTeam(
        Guid teamId, MeetingScope scope, Guid organizerId, MeetingDetails details, IReadOnlyCollection<Guid>? attendeeIds, DateTime now) =>
        Schedule(null, teamId, scope, organizerId, details, attendeeIds, now);

    public MeetingAttendee? AttendeeOf(Guid userId) => _attendees.FirstOrDefault(a => a.UserId == userId);

    /// <summary>The organizer while still a member, or any manager.</summary>
    public bool CanEdit(MeetingScope scope, Guid userId) =>
        scope.CanManage(userId) || userId == OrganizerId && scope.IsMember(userId);

    /// <summary>
    /// Replaces the details. <paramref name="attendeeIds"/> null keeps the attendees; otherwise it is the new list
    /// (the organizer always stays). Moving the meeting resets every answer except the organizer's.
    /// </summary>
    public Result Update(MeetingScope scope, Guid actorId, MeetingDetails details, IReadOnlyCollection<Guid>? attendeeIds, DateTime now)
    {
        if (!CanEdit(scope, actorId))
            return MeetingErrors.NotAllowed;

        if (EnsureOpen(now) is { } closed)
            return closed;

        if (details.StartsAt <= now)
            return MeetingErrors.StartsInPast;

        var wanted = attendeeIds is null ? _attendees.Select(a => a.UserId).ToHashSet() : null;
        if (attendeeIds is not null)
        {
            var picked = PickAttendees(scope, OrganizerId, attendeeIds);
            if (picked.IsFailure)
                return picked.Error;
            wanted = picked.Value;
        }

        var timeChanged = details.StartsAt != StartsAt || details.DurationMinutes != DurationMinutes;
        SetDetails(details);

        if (timeChanged)
        {
            ReminderSentAt = null;
            foreach (var attendee in _attendees.Where(a => a.UserId != OrganizerId))
                attendee.Reset();
        }

        _attendees.RemoveAll(a => !wanted!.Contains(a.UserId));
        var kept = _attendees.Select(a => a.UserId).ToList();
        var added = wanted!.Except(kept).ToList();
        foreach (var userId in added)
            _attendees.Add(MeetingAttendee.Create(Id, userId, RsvpStatus.Pending, now));

        Raise(new MeetingUpdated(Id, actorId, kept, added, timeChanged));
        return Result.Success();
    }

    public Result Cancel(MeetingScope scope, Guid actorId, DateTime now)
    {
        if (!CanEdit(scope, actorId))
            return MeetingErrors.NotAllowed;

        if (EnsureOpen(now) is { } closed)
            return closed;

        Status = MeetingStatus.Cancelled;
        CancelledAt = now;
        Raise(new MeetingCancelled(Id, actorId, _attendees.Select(a => a.UserId).ToList()));
        return Result.Success();
    }

    /// <summary>An attendee answers Accepted, Declined or Tentative, and can change it until the meeting starts.</summary>
    public Result Respond(Guid userId, RsvpStatus response, DateTime now)
    {
        var attendee = AttendeeOf(userId);
        if (attendee is null)
            return MeetingErrors.NotAttendee;

        if (response == RsvpStatus.Pending || !Enum.IsDefined(response))
            return MeetingErrors.InvalidResponse;

        if (EnsureOpen(now) is { } closed)
            return closed;

        attendee.Respond(response, now);
        return Result.Success();
    }

    /// <summary>
    /// The project or team was deleted: cancels the meeting if it hasn't ended, without notifying anyone
    /// (the deletion has its own notification). Returns false when nothing changed.
    /// </summary>
    public bool CancelWithoutNotice(DateTime now)
    {
        if (Status != MeetingStatus.Scheduled || EndsAt <= now)
            return false;

        Status = MeetingStatus.Cancelled;
        CancelledAt = now;
        return true;
    }

    /// <summary>Takes people who are no longer members out of an upcoming meeting. Returns how many were removed.</summary>
    public int RemoveAttendeesOutside(MeetingScope scope, DateTime now)
    {
        if (Status != MeetingStatus.Scheduled || StartsAt <= now)
            return 0;

        return _attendees.RemoveAll(a => !scope.IsMember(a.UserId));
    }

    /// <summary>
    /// Marks the reminder as sent when the meeting starts within <paramref name="lead"/> and none was sent yet.
    /// Returns false when no reminder is due.
    /// </summary>
    public bool SendReminderIfDue(DateTime now, TimeSpan lead)
    {
        if (Status != MeetingStatus.Scheduled || ReminderSentAt is not null || StartsAt <= now || StartsAt > now + lead)
            return false;

        ReminderSentAt = now;
        Raise(new MeetingReminderDue(Id, _attendees.Where(a => a.Response != RsvpStatus.Declined).Select(a => a.UserId).ToList()));
        return true;
    }

    private static Result<Meeting> Schedule(
        Guid? projectId, Guid? teamId, MeetingScope scope, Guid organizerId, MeetingDetails details,
        IReadOnlyCollection<Guid>? attendeeIds, DateTime now)
    {
        if (!scope.CanManage(organizerId))
            return MeetingErrors.NotAllowed;

        if (details.StartsAt <= now)
            return MeetingErrors.StartsInPast;

        var attendees = attendeeIds is null ? scope.Members.ToHashSet() : null;
        if (attendeeIds is not null)
        {
            var picked = PickAttendees(scope, organizerId, attendeeIds);
            if (picked.IsFailure)
                return picked.Error;
            attendees = picked.Value;
        }

        attendees!.Add(organizerId);
        var meeting = new Meeting { ProjectId = projectId, TeamId = teamId, OrganizerId = organizerId, Status = MeetingStatus.Scheduled };
        meeting.SetDetails(details);
        foreach (var userId in attendees)
        {
            var response = userId == organizerId ? RsvpStatus.Accepted : RsvpStatus.Pending;
            meeting._attendees.Add(MeetingAttendee.Create(meeting.Id, userId, response, now));
        }

        meeting.Raise(new MeetingScheduled(meeting.Id, organizerId, attendees.ToList()));
        return meeting;
    }

    private static Result<HashSet<Guid>> PickAttendees(MeetingScope scope, Guid organizerId, IReadOnlyCollection<Guid> attendeeIds)
    {
        var picked = attendeeIds.ToHashSet();
        if (!picked.All(scope.IsMember))
            return MeetingErrors.AttendeeNotMember;

        picked.Add(organizerId);
        return picked;
    }

    private Error? EnsureOpen(DateTime now) =>
        Status == MeetingStatus.Cancelled ? MeetingErrors.Cancelled
        : StartsAt <= now ? MeetingErrors.AlreadyStarted
        : null;

    private void SetDetails(MeetingDetails details)
    {
        Title = details.Title.Trim();
        Description = Clean(details.Description);
        StartsAt = details.StartsAt;
        DurationMinutes = details.DurationMinutes;
        EndsAt = details.StartsAt.AddMinutes(details.DurationMinutes);
        LocationType = details.LocationType;
        Link = Clean(details.Link);
        Location = Clean(details.Location);
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

public sealed class MeetingAttendee : Entity
{
    private MeetingAttendee() { }

    public Guid MeetingId { get; private set; }
    public Guid UserId { get; private set; }
    public RsvpStatus Response { get; private set; }

    /// <summary>When the answer was given; null while Pending.</summary>
    public DateTime? RespondedAt { get; private set; }

    internal static MeetingAttendee Create(Guid meetingId, Guid userId, RsvpStatus response, DateTime now) =>
        new()
        {
            MeetingId = meetingId,
            UserId = userId,
            Response = response,
            RespondedAt = response == RsvpStatus.Pending ? null : now
        };

    internal void Respond(RsvpStatus response, DateTime now)
    {
        Response = response;
        RespondedAt = now;
    }

    internal void Reset()
    {
        Response = RsvpStatus.Pending;
        RespondedAt = null;
    }
}

public static class MeetingErrors
{
    public static readonly Error NotFound = Error.NotFound("Meeting.NotFound", "Meeting not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Meeting.NotAllowed", "You don't have permission to do this with this meeting.");
    public static readonly Error NotAttendee = Error.Forbidden("Meeting.NotAttendee", "You aren't invited to this meeting.");
    public static readonly Error Cancelled = Error.Conflict("Meeting.Cancelled", "The meeting was cancelled.");
    public static readonly Error AlreadyStarted = Error.Conflict("Meeting.AlreadyStarted", "The meeting has already started.");
    public static readonly Error StartsInPast = Error.Validation("Meeting.StartsInPast", "The meeting must start in the future.");
    public static readonly Error AttendeeNotMember = Error.Validation("Meeting.AttendeeNotMember", "Attendees must be members of the project or team.");
    public static readonly Error InvalidResponse = Error.Validation("Meeting.InvalidResponse", "Answer Accepted, Declined or Tentative.");
}
