using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Common;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Meetings;

public sealed record MeetingUserResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

public sealed record MeetingAttendeeResponse(
    Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl, RsvpStatus Response, DateTime? RespondedAt);

/// <param name="HostName">The project's or team's name.</param>
/// <param name="MyResponse">The caller's answer, or null when they aren't invited.</param>
public sealed record MeetingSummaryResponse(
    Guid Id,
    Guid? ProjectId,
    Guid? TeamId,
    string HostName,
    string Title,
    DateTime StartsAt,
    int DurationMinutes,
    DateTime EndsAt,
    MeetingLocationType LocationType,
    string? Link,
    string? Location,
    MeetingStatus Status,
    MeetingUserResponse Organizer,
    int AttendeeCount,
    RsvpStatus? MyResponse);

/// <param name="CanEdit">The caller may edit and cancel it (organizer or manager), ignoring whether it is still open.</param>
public sealed record MeetingDetailsResponse(
    Guid Id,
    Guid? ProjectId,
    Guid? TeamId,
    string HostName,
    string Title,
    string? Description,
    DateTime StartsAt,
    int DurationMinutes,
    DateTime EndsAt,
    MeetingLocationType LocationType,
    string? Link,
    string? Location,
    MeetingStatus Status,
    DateTime? CancelledAt,
    MeetingUserResponse Organizer,
    IReadOnlyList<MeetingAttendeeResponse> Attendees,
    RsvpStatus? MyResponse,
    bool CanEdit,
    DateTime CreatedAt,
    DateTime? UpdatedAt);

public sealed class MeetingOptions
{
    public const string SectionName = "Meetings";

    /// <summary>The reminder goes out this many minutes before the start.</summary>
    public int ReminderMinutesBefore { get; init; } = 15;

    public bool RemindersEnabled { get; init; } = true;
    public int ReminderIntervalMinutes { get; init; } = 1;
}

/// <summary>What every schedule/update request carries. <see cref="AttendeeIds"/> null means everyone (or, on update, unchanged).</summary>
public interface IMeetingInput
{
    string Title { get; }
    string? Description { get; }
    DateTimeOffset StartsAt { get; }
    int DurationMinutes { get; }
    MeetingLocationType LocationType { get; }
    string? Link { get; }
    string? Location { get; }
    IReadOnlyCollection<Guid>? AttendeeIds { get; }
}

internal static class MeetingInputs
{
    public static MeetingDetails ToDetails(this IMeetingInput input) =>
        new(input.Title, input.Description, input.StartsAt.UtcDateTime, input.DurationMinutes, input.LocationType, input.Link, input.Location);
}

internal abstract class MeetingInputValidator<T> : AbstractValidator<T> where T : IMeetingInput
{
    protected MeetingInputValidator()
    {
        RuleFor(x => x.Title).NotEmpty()
            .Must(t => t.Trim().Length <= Meeting.TitleMaxLength)
            .WithMessage($"Title must be 1 to {Meeting.TitleMaxLength} characters.");
        RuleFor(x => x.Description).MaximumLength(Meeting.DescriptionMaxLength);
        RuleFor(x => x.StartsAt).NotEmpty();
        RuleFor(x => x.DurationMinutes).InclusiveBetween(Meeting.MinDurationMinutes, Meeting.MaxDurationMinutes);
        RuleFor(x => x.LocationType).IsInEnum();

        RuleFor(x => x.Link).NotEmpty().When(x => x.LocationType == MeetingLocationType.Online)
            .WithMessage("Online meetings need a link.");
        RuleFor(x => x.Link).MaximumLength(Meeting.LinkMaxLength)
            .Must(BeHttpUrl).When(x => !string.IsNullOrWhiteSpace(x.Link))
            .WithMessage("Link must be an http or https URL.");

        RuleFor(x => x.Location).NotEmpty().When(x => x.LocationType == MeetingLocationType.InPerson)
            .WithMessage("In-person meetings need a location.");
        RuleFor(x => x.Location).MaximumLength(Meeting.LocationMaxLength);

        RuleFor(x => x.AttendeeIds)
            .Must(ids => ids!.Count <= Meeting.MaxAttendees).WithMessage($"A meeting can have at most {Meeting.MaxAttendees} attendees.")
            .Must(ids => ids!.All(id => id != Guid.Empty)).WithMessage("Attendee ids can't be empty.")
            .When(x => x.AttendeeIds is not null);
    }

    private static bool BeHttpUrl(string? link) =>
        Uri.TryCreate(link?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

/// <summary>A loaded project or team with its meeting scope.</summary>
internal sealed record MeetingHost(Guid? ProjectId, Guid? TeamId, MeetingScope Scope, bool IsPublic, Error? Suspended = null)
{
    /// <summary>
    /// Members pass. Outsiders get 403 for public projects/teams and <paramref name="notFound"/> for private ones,
    /// which never reveal that they exist.
    /// </summary>
    public Error? Guard(Guid userId, Error notFound) =>
        Scope.IsMember(userId) ? null : IsPublic ? MeetingErrors.NotAllowed : notFound;
}

internal static class MeetingQueries
{
    public static async Task<MeetingHost?> LoadProjectHostAsync(this IApplicationDbContext db, Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId, cancellationToken);
        return access is null
            ? null
            : new MeetingHost(projectId, null, MeetingScope.ForProject(access.Project, access.Team), access.Project.IsPublic,
                access.Project.IsSuspended ? ProjectErrors.Suspended : null);
    }

    public static async Task<MeetingHost?> LoadTeamHostAsync(this IApplicationDbContext db, Guid teamId, CancellationToken cancellationToken)
    {
        var team = await db.LoadTeamAsync(teamId, cancellationToken);
        return team is null
            ? null
            : new MeetingHost(null, teamId, MeetingScope.ForTeam(team), team.IsPublic, team.IsSuspended ? TeamErrors.Suspended : null);
    }

    /// <summary>The meeting's live project or team; null when it was deleted.</summary>
    public static Task<MeetingHost?> LoadHostAsync(this IApplicationDbContext db, Meeting meeting, Guid userId, CancellationToken cancellationToken) =>
        meeting.ProjectId is { } projectId
            ? db.LoadProjectHostAsync(projectId, userId, cancellationToken)
            : db.LoadTeamHostAsync(meeting.TeamId!.Value, cancellationToken);

    /// <summary>A meeting with its attendees, plus its host. Null (not found) when either is missing.</summary>
    public static async Task<(Meeting Meeting, MeetingHost Host)?> LoadMeetingAsync(
        this IApplicationDbContext db, Guid meetingId, Guid userId, CancellationToken cancellationToken)
    {
        var meeting = await db.Meetings.Include(m => m.Attendees).FirstOrDefaultAsync(m => m.Id == meetingId, cancellationToken);
        if (meeting is null)
            return null;

        var host = await db.LoadHostAsync(meeting, userId, cancellationToken);
        return host is null ? null : (meeting, host);
    }

    /// <summary>
    /// Meetings that end after <paramref name="from"/> (default: now, so ongoing and upcoming ones) and start before
    /// <paramref name="to"/>.
    /// </summary>
    public static IQueryable<Meeting> InWindow(
        this IQueryable<Meeting> meetings, DateTimeOffset? from, DateTimeOffset? to, bool includeCancelled, DateTime now)
    {
        var start = from?.UtcDateTime ?? now;
        meetings = meetings.Where(m => m.EndsAt > start);
        if (to is { } end)
        {
            var endUtc = end.UtcDateTime;
            meetings = meetings.Where(m => m.StartsAt < endUtc);
        }

        if (!includeCancelled)
            meetings = meetings.Where(m => m.Status == MeetingStatus.Scheduled);

        return meetings;
    }

    /// <summary>Soonest first.</summary>
    public static IQueryable<MeetingSummaryResponse> ToSummaries(this IQueryable<Meeting> meetings, IApplicationDbContext db, Guid userId) =>
        from m in meetings
        join o in db.Users on m.OrganizerId equals o.Id
        orderby m.StartsAt, m.Id
        select new MeetingSummaryResponse(
            m.Id,
            m.ProjectId,
            m.TeamId,
            (m.ProjectId != null
                ? db.Projects.IgnoreQueryFilters().Where(p => p.Id == m.ProjectId).Select(p => p.Name).FirstOrDefault()
                : db.Teams.IgnoreQueryFilters().Where(t => t.Id == m.TeamId).Select(t => t.Name).FirstOrDefault()) ?? string.Empty,
            m.Title,
            m.StartsAt,
            m.DurationMinutes,
            m.EndsAt,
            m.LocationType,
            m.Link,
            m.Location,
            m.Status,
            new MeetingUserResponse(o.Id, o.UserName!, o.FirstName, o.LastName, o.PhotoUrl),
            m.Attendees.Count,
            m.Attendees.Where(a => a.UserId == userId).Select(a => (RsvpStatus?)a.Response).FirstOrDefault());

    public static async Task<MeetingDetailsResponse> ToDetailsAsync(
        this IApplicationDbContext db, Meeting meeting, MeetingHost host, Guid userId, CancellationToken cancellationToken)
    {
        var hostName = meeting.ProjectId is { } projectId
            ? await db.Projects.Where(p => p.Id == projectId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken)
            : await db.Teams.Where(t => t.Id == meeting.TeamId).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);

        var organizer = await db.Users
            .Where(u => u.Id == meeting.OrganizerId)
            .Select(u => new MeetingUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl))
            .FirstAsync(cancellationToken);

        var attendees = await db.MeetingAttendees
            .Where(a => a.MeetingId == meeting.Id)
            .Join(db.Users, a => a.UserId, u => u.Id, (a, u) => new { a, u })
            .OrderBy(x => x.u.FirstName).ThenBy(x => x.u.LastName)
            .Select(x => new MeetingAttendeeResponse(x.u.Id, x.u.UserName!, x.u.FirstName, x.u.LastName, x.u.PhotoUrl, x.a.Response, x.a.RespondedAt))
            .ToListAsync(cancellationToken);

        return new MeetingDetailsResponse(
            meeting.Id,
            meeting.ProjectId,
            meeting.TeamId,
            hostName ?? string.Empty,
            meeting.Title,
            meeting.Description,
            meeting.StartsAt,
            meeting.DurationMinutes,
            meeting.EndsAt,
            meeting.LocationType,
            meeting.Link,
            meeting.Location,
            meeting.Status,
            meeting.CancelledAt,
            organizer,
            attendees,
            meeting.AttendeeOf(userId)?.Response,
            meeting.CanEdit(host.Scope, userId),
            meeting.CreatedAt,
            meeting.UpdatedAt);
    }
}
