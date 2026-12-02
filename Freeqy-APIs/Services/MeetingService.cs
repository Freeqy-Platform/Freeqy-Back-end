using Freeqy_APIs.Abstractions;
using Freeqy_APIs.Contracts.Meetings;
using Freeqy_APIs.Entities;
using Freeqy_APIs.Enums;
using Freeqy_APIs.Errors;
using Freeqy_APIs.Persistence;
using Mapster;
using Microsoft.EntityFrameworkCore;

namespace Freeqy_APIs.Services;

public class MeetingService(ApplicationDbContext context) : IMeetingService
{
    private readonly ApplicationDbContext _context = context;

    public async Task<Result<MeetingResponse>> CreateMeetingAsync(CreateMeetingRequest request, string userId, CancellationToken cancellationToken = default)
    {
        // Validate meeting type
        if (!Enum.IsDefined(typeof(MeetingType), request.Type))
            return Result.Failure<MeetingResponse>(MeetingErrors.InvalidMeetingType);

        // Validate location for offline meetings
        if (request.Type == MeetingType.Offline && string.IsNullOrWhiteSpace(request.Location))
            return Result.Failure<MeetingResponse>(MeetingErrors.LocationRequiredForOfflineMeeting);

        // Verify project exists and user has permission
        var access = await CheckProjectAccessAsync(request.ProjectId, userId, cancellationToken);
        if (access.IsFailure)
            return Result.Failure<MeetingResponse>(access.Error);

        var meeting = request.Adapt<Meeting>();
        meeting.ProjectId = request.ProjectId;
        meeting.CreatedByUserId = userId;

        _context.Meetings.Add(meeting);
        await _context.SaveChangesAsync(cancellationToken);

        return Result.Success(meeting.Adapt<MeetingResponse>());
    }

    public async Task<Result<MeetingResponse>> GetMeetingByIdAsync(string meetingId, string userId, CancellationToken cancellationToken = default)
    {
        var meeting = await _context.Meetings
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == meetingId, cancellationToken);

        if (meeting is null)
            return Result.Failure<MeetingResponse>(MeetingErrors.MeetingNotFound);

        // Hide meetings of projects the caller doesn't belong to (404, not 403, to avoid leaking existence)
        var access = await CheckProjectAccessAsync(meeting.ProjectId, userId, cancellationToken);
        if (access.IsFailure)
            return Result.Failure<MeetingResponse>(MeetingErrors.MeetingNotFound);

        return Result.Success(meeting.Adapt<MeetingResponse>());
    }

    public async Task<Result<List<MeetingResponse>>> GetMeetingsByProjectIdAsync(string projectId, string userId, CancellationToken cancellationToken = default)
    {
        var access = await CheckProjectAccessAsync(projectId, userId, cancellationToken);
        if (access.IsFailure)
            return Result.Failure<List<MeetingResponse>>(access.Error);

        var meetings = await _context.Meetings
            .Where(m => m.ProjectId == projectId)
            .OrderBy(m => m.ScheduledAt)
            .ToListAsync(cancellationToken);

        return Result.Success(meetings.Adapt<List<MeetingResponse>>());
    }

    public async Task<Result<List<MeetingResponse>>> GetUpcomingMeetingsForProjectAsync(string projectId, string userId, CancellationToken cancellationToken = default)
    {
        var access = await CheckProjectAccessAsync(projectId, userId, cancellationToken);
        if (access.IsFailure)
            return Result.Failure<List<MeetingResponse>>(access.Error);

        var now = DateTime.UtcNow;
        var meetings = await _context.Meetings
            .Where(m => m.ProjectId == projectId && m.ScheduledAt > now)
            .OrderBy(m => m.ScheduledAt)
            .ToListAsync(cancellationToken);

        return Result.Success(meetings.Adapt<List<MeetingResponse>>());
    }

    public async Task<Result<MeetingResponse>> UpdateMeetingAsync(string meetingId, UpdateMeetingRequest request, string userId, CancellationToken cancellationToken = default)
    {
        // Validate meeting type
        if (!Enum.IsDefined(typeof(MeetingType), request.Type))
            return Result.Failure<MeetingResponse>(MeetingErrors.InvalidMeetingType);

        // Validate location for offline meetings
        if (request.Type == MeetingType.Offline && string.IsNullOrWhiteSpace(request.Location))
            return Result.Failure<MeetingResponse>(MeetingErrors.LocationRequiredForOfflineMeeting);

        var meeting = await _context.Meetings
            .FirstOrDefaultAsync(m => m.Id == meetingId, cancellationToken);

        if (meeting is null)
            return Result.Failure<MeetingResponse>(MeetingErrors.MeetingNotFound);

        // Only the meeting creator or the project owner can update it
        if (!await CanManageMeetingAsync(meeting, userId, cancellationToken))
            return Result.Failure<MeetingResponse>(MeetingErrors.CannotUpdateMeetingNotCreatedByUser);

        meeting.Title = request.Title;
        meeting.Description = request.Description;
        meeting.ScheduledAt = request.ScheduledAt;
        meeting.Type = request.Type;
        meeting.MeetingLink = request.MeetingLink;
        meeting.Location = request.Location;
        meeting.UpdatedAt = DateTime.UtcNow;

        _context.Meetings.Update(meeting);
        await _context.SaveChangesAsync(cancellationToken);

        return Result.Success(meeting.Adapt<MeetingResponse>());
    }

    public async Task<Result> DeleteMeetingAsync(string meetingId, string userId, CancellationToken cancellationToken = default)
    {
        var meeting = await _context.Meetings
            .FirstOrDefaultAsync(m => m.Id == meetingId, cancellationToken);

        if (meeting is null)
            return Result.Failure(MeetingErrors.MeetingNotFound);

        // Only the meeting creator or the project owner can delete it
        if (!await CanManageMeetingAsync(meeting, userId, cancellationToken))
            return Result.Failure(MeetingErrors.CannotDeleteMeetingNotCreatedByUser);

        _context.Meetings.Remove(meeting);
        await _context.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    /// <summary>
    /// Succeeds when the project exists (not deleted) and the user is its owner or an active member.
    /// </summary>
    private async Task<Result> CheckProjectAccessAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        var project = await _context.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId && p.DeletedAt == null)
            .Select(p => new { p.OwnerId })
            .FirstOrDefaultAsync(cancellationToken);

        if (project is null)
            return Result.Failure(MeetingErrors.ProjectNotFound);

        var isMember = project.OwnerId == userId ||
            await _context.ProjectMembers
                .AnyAsync(pm => pm.ProjectId == projectId && pm.UserId == userId && pm.IsActive, cancellationToken);

        return isMember ? Result.Success() : Result.Failure(MeetingErrors.Unauthorized);
    }

    private async Task<bool> CanManageMeetingAsync(Meeting meeting, string userId, CancellationToken cancellationToken)
    {
        if (meeting.CreatedByUserId == userId)
            return true;

        return await _context.Projects
            .AnyAsync(p => p.Id == meeting.ProjectId && p.OwnerId == userId, cancellationToken);
    }
}
