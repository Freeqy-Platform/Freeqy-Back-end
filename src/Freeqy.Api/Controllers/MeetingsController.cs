using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Meetings;
using Freeqy.Domain.Meetings;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// Meetings of a project or a team. Members see them; managers (project Owner/Lead, team Owner/Admin) schedule them;
/// the organizer or a manager edits and cancels; attendees answer. Times are UTC. Outsiders get 403 for public
/// projects/teams and 404 for private ones.
/// </summary>
[Route("api/v1")]
[Authorize]
public sealed class MeetingsController(ISender sender) : ApiController
{
    // ---------- Project and team meetings ----------

    /// <summary>By default the meetings that haven't ended, soonest first. Use from/to to pick another window.</summary>
    [HttpGet("projects/{projectId:guid}/meetings")]
    [ProducesResponseType<PagedResponse<MeetingSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ProjectMeetings(Guid projectId, [FromQuery] ListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(projectId, null), cancellationToken), Ok);

    /// <summary>attendeeIds null invites every project member.</summary>
    [HttpPost("projects/{projectId:guid}/meetings")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> ScheduleForProject(Guid projectId, MeetingRequest request, CancellationToken cancellationToken) =>
        Created(await sender.Send(request.ToSchedule(projectId, null), cancellationToken));

    [HttpGet("teams/{teamId:guid}/meetings")]
    [ProducesResponseType<PagedResponse<MeetingSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TeamMeetings(Guid teamId, [FromQuery] ListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(request.ToQuery(null, teamId), cancellationToken), Ok);

    /// <summary>attendeeIds null invites every team member.</summary>
    [HttpPost("teams/{teamId:guid}/meetings")]
    [ProducesResponseType<CreatedResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> ScheduleForTeam(Guid teamId, MeetingRequest request, CancellationToken cancellationToken) =>
        Created(await sender.Send(request.ToSchedule(null, teamId), cancellationToken));

    // ---------- Meetings ----------

    /// <summary>Meetings the caller is invited to.</summary>
    [HttpGet("meetings/mine")]
    [ProducesResponseType<PagedResponse<MeetingSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine([FromQuery] ListRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new ListMyMeetingsQuery(request.From, request.To, request.IncludeCancelled, request.Page, request.PageSize),
            cancellationToken), Ok);

    [HttpGet("meetings/{meetingId:guid}")]
    [ProducesResponseType<MeetingDetailsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(Guid meetingId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetMeetingQuery(meetingId), cancellationToken), Ok);

    /// <summary>Replaces the details. attendeeIds null keeps the attendees. Moving the meeting resets the answers.</summary>
    [HttpPut("meetings/{meetingId:guid}")]
    public async Task<IActionResult> Update(Guid meetingId, MeetingRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateMeetingCommand(
            meetingId, request.Title, request.Description, request.StartsAt, request.DurationMinutes,
            request.LocationType, request.Link, request.Location, request.AttendeeIds), cancellationToken), NoContent);

    [HttpPost("meetings/{meetingId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid meetingId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new CancelMeetingCommand(meetingId), cancellationToken), NoContent);

    /// <summary>The caller's answer: Accepted, Declined or Tentative.</summary>
    [HttpPut("meetings/{meetingId:guid}/response")]
    public async Task<IActionResult> Respond(Guid meetingId, RsvpRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new RespondToMeetingCommand(meetingId, request.Response), cancellationToken), NoContent);

    private IActionResult Created(Domain.Common.Result<Guid> result) =>
        Match(result, id => CreatedAtAction(nameof(Get), new { meetingId = id }, new CreatedResponse(id)));

    public sealed record CreatedResponse(Guid Id);

    /// <summary>startsAt takes an offset (e.g. 2026-12-10T18:00:00+02:00) or UTC (Z); it is stored in UTC.</summary>
    public sealed record MeetingRequest(
        string Title,
        string? Description,
        DateTimeOffset StartsAt,
        int DurationMinutes,
        MeetingLocationType LocationType,
        string? Link,
        string? Location,
        IReadOnlyCollection<Guid>? AttendeeIds)
    {
        public ScheduleMeetingCommand ToSchedule(Guid? projectId, Guid? teamId) =>
            new(projectId, teamId, Title, Description, StartsAt, DurationMinutes, LocationType, Link, Location, AttendeeIds);
    }

    public sealed record ListRequest(
        DateTimeOffset? From = null,
        DateTimeOffset? To = null,
        bool IncludeCancelled = false,
        int Page = 1,
        int PageSize = Paging.DefaultPageSize)
    {
        public ListMeetingsQuery ToQuery(Guid? projectId, Guid? teamId) =>
            new(projectId, teamId, From, To, IncludeCancelled, Page, PageSize);
    }

    public sealed record RsvpRequest(RsvpStatus Response);
}
