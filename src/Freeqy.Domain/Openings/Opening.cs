using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Domain.Openings;

public enum OpeningStatus
{
    /// <summary>Takes requests (until <see cref="Opening.ClosesAt"/>, if set).</summary>
    Open = 1,

    /// <summary>Every seat is taken. Set and cleared automatically as seats change.</summary>
    Filled = 2,

    /// <summary>Closed by a manager or because the project/team was deleted.</summary>
    Closed = 3
}

public enum JoinRequestStatus
{
    Pending = 1,
    Accepted = 2,

    /// <summary>By a manager, or automatically when the opening filled or closed.</summary>
    Rejected = 3,

    Withdrawn = 4
}

public sealed record JoinRequestCreated(Guid OpeningId, Guid JoinRequestId, Guid ApplicantId) : IDomainEvent;

/// <param name="RejectedById">The manager, or null when it was rejected automatically.</param>
public sealed record JoinRequestRejected(Guid OpeningId, Guid JoinRequestId, Guid ApplicantId, Guid? RejectedById, string? Reason) : IDomainEvent;

/// <summary>
/// The people of the project or team an opening belongs to, and whether it takes new members. Built only from
/// <see cref="Project.ActorFor"/> and <see cref="Team.CanManage"/>, so openings follow the same rules.
/// </summary>
public sealed class OpeningScope
{
    private readonly Func<Guid, Error?> _joinBlocker;

    private OpeningScope(IEnumerable<Guid> members, IEnumerable<Guid> managers, bool isPublic, Func<Guid, Error?> joinBlocker)
    {
        Members = members.ToHashSet();
        Managers = managers.Where(Members.Contains).ToHashSet();
        IsPublic = isPublic;
        _joinBlocker = joinBlocker;
    }

    /// <summary>Project members (with the owning team's Owner/Admins), or team members.</summary>
    public IReadOnlySet<Guid> Members { get; }

    /// <summary>Project Owner/Leads (with the owning team's Owner/Admins), or team Owner/Admins.</summary>
    public IReadOnlySet<Guid> Managers { get; }

    public bool IsPublic { get; }

    public bool IsMember(Guid userId) => Members.Contains(userId);

    public bool CanManage(Guid userId) => Managers.Contains(userId);

    public bool IsVisibleTo(Guid? userId) => IsPublic || (userId is { } id && IsMember(id));

    /// <summary>Why <paramref name="userId"/> can't join (already in, full, archived project), or null.</summary>
    public Error? JoinBlocker(Guid userId) =>
        IsMember(userId) ? OpeningErrors.AlreadyMember : _joinBlocker(userId);

    /// <summary>Why no opening can be created or reopened right now (archived project), or null.</summary>
    public Error? HostBlocker { get; private init; }

    public static OpeningScope ForProject(Project project, Team? owningTeam)
    {
        var actors = project.Members.Select(m => m.UserId)
            .Concat(owningTeam?.Members.Select(m => m.UserId) ?? [])
            .Distinct()
            .Select(id => project.ActorFor(id, owningTeam))
            .Where(actor => actor.Role is not null)
            .ToList();

        return new OpeningScope(
            actors.Select(a => a.UserId),
            actors.Where(a => a.CanManage).Select(a => a.UserId),
            project.IsPublic,
            project.JoinBlocker)
        {
            HostBlocker = project.IsSuspended ? ProjectErrors.Suspended
                : project.Status == ProjectStatus.Archived ? ProjectErrors.Archived
                : null
        };
    }

    public static OpeningScope ForTeam(Team team)
    {
        var members = team.Members.Select(m => m.UserId).ToList();
        return new OpeningScope(members, members.Where(team.CanManage), team.IsPublic, team.JoinBlocker)
        {
            HostBlocker = team.IsSuspended ? TeamErrors.Suspended : null
        };
    }
}

/// <summary>The editable part of an opening. <paramref name="ClosesAt"/> is UTC.</summary>
public sealed record OpeningDetails(
    string Title,
    string? Description,
    int Seats,
    IReadOnlyCollection<Guid> SkillIds,
    DateTime? ClosesAt);

/// <summary>
/// A role a project or a team wants to fill ("Flutter Developer"), which users apply to with a join request. Rules:
/// <list type="bullet">
/// <item>Managers of the project or team create, edit, close and reopen openings and answer requests.</item>
/// <item>One pending request per user and opening. Applicants withdraw theirs, and may apply again after a rejection or a withdrawal.</item>
/// <item>Accepting a request takes a seat; when every seat is taken the opening is Filled and its other pending requests are rejected.</item>
/// <item>After <see cref="ClosesAt"/> nobody can apply, but pending requests can still be answered.</item>
/// </list>
/// Adding the member is done by the project or team (<see cref="Project.AddMemberFromRequest"/>, <see cref="Team.AddMemberFromRequest"/>).
/// </summary>
public sealed class Opening : Entity, IAuditable
{
    public const int TitleMaxLength = 100;
    public const int DescriptionMaxLength = 2000;
    public const int MinSeats = 1;
    public const int MaxSeats = 10;
    public const int MinSkills = 1;
    public const int MaxSkills = 10;
    public const int MessageMaxLength = 1000;
    public const int ReasonMaxLength = 500;

    /// <summary>Open or Filled openings per project or team.</summary>
    public const int MaxActivePerHost = 20;

    public const string FilledReason = "All the seats of this opening were filled.";
    public const string ClosedReason = "The opening was closed.";

    private readonly List<OpeningSkill> _skills = [];
    private readonly List<JoinRequest> _requests = [];

    private Opening() { }

    /// <summary>Set for a project opening.</summary>
    public Guid? ProjectId { get; private set; }

    /// <summary>Set for a team opening.</summary>
    public Guid? TeamId { get; private set; }

    public Guid CreatedById { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public int Seats { get; private set; }

    /// <summary>Accepted requests.</summary>
    public int FilledSeats { get; private set; }

    public OpeningStatus Status { get; private set; }

    /// <summary>UTC. Applications stop after it.</summary>
    public DateTime? ClosesAt { get; private set; }

    public DateTime? ClosedAt { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public IReadOnlyCollection<OpeningSkill> Skills => _skills.AsReadOnly();
    public IReadOnlyCollection<JoinRequest> Requests => _requests.AsReadOnly();

    public static Result<Opening> ForProject(Guid projectId, OpeningScope scope, Guid actorId, OpeningDetails details, DateTime now) =>
        Create(scope, actorId, details, now, o => o.ProjectId = projectId);

    public static Result<Opening> ForTeam(Guid teamId, OpeningScope scope, Guid actorId, OpeningDetails details, DateTime now) =>
        Create(scope, actorId, details, now, o => o.TeamId = teamId);

    /// <summary>Open and before its closing date.</summary>
    public bool TakesRequests(DateTime now) => Status == OpeningStatus.Open && (ClosesAt is null || ClosesAt > now);

    public JoinRequest? PendingRequestOf(Guid userId) =>
        _requests.FirstOrDefault(r => r.ApplicantId == userId && r.Status == JoinRequestStatus.Pending);

    /// <summary>Replaces the details. Seats can't drop below the filled ones; the status follows the seats unless Closed.</summary>
    public Result Update(OpeningScope scope, Guid actorId, OpeningDetails details, DateTime now)
    {
        if (!scope.CanManage(actorId))
            return OpeningErrors.NotAllowed;

        // A suspended host is read-only (an archived project's openings can still be edited, as before)
        if (scope.HostBlocker is { } blocked && (blocked == ProjectErrors.Suspended || blocked == TeamErrors.Suspended))
            return blocked;

        if (details.Seats < FilledSeats)
            return OpeningErrors.SeatsBelowFilled(FilledSeats);

        if (details.ClosesAt != ClosesAt && details.ClosesAt <= now)
            return OpeningErrors.ClosesInPast;

        SetDetails(details);
        if (Status != OpeningStatus.Closed)
            FollowSeats(now);

        return Result.Success();
    }

    /// <summary>Stops the opening and rejects its pending requests.</summary>
    public Result Close(OpeningScope scope, Guid actorId, DateTime now)
    {
        if (!scope.CanManage(actorId))
            return OpeningErrors.NotAllowed;

        if (Status == OpeningStatus.Closed)
            return OpeningErrors.AlreadyClosed;

        CloseAndRejectPending(ClosedReason, now);
        return Result.Success();
    }

    /// <summary>Opens a closed opening again (Filled if no seat is left). An expired closing date must be changed first.</summary>
    public Result Reopen(OpeningScope scope, Guid actorId, DateTime now)
    {
        if (!scope.CanManage(actorId))
            return OpeningErrors.NotAllowed;

        if (Status != OpeningStatus.Closed)
            return OpeningErrors.NotClosed;

        if (scope.HostBlocker is { } blocked)
            return blocked;

        if (ClosesAt <= now)
            return OpeningErrors.Expired;

        ClosedAt = null;
        Status = FilledSeats >= Seats ? OpeningStatus.Filled : OpeningStatus.Open;
        return Result.Success();
    }

    /// <summary>
    /// The caller asks to join. They must be able to see the host and not be in it. The per-user team limit is the
    /// handler's to check.
    /// </summary>
    public Result<JoinRequest> Apply(OpeningScope scope, Guid userId, string? message, DateTime now)
    {
        if (scope.JoinBlocker(userId) is { } blocked)
            return blocked;

        if (!TakesRequests(now))
            return OpeningErrors.NotOpen;

        if (PendingRequestOf(userId) is not null)
            return OpeningErrors.AlreadyApplied;

        var request = JoinRequest.Create(Id, userId, message, now);
        _requests.Add(request);
        Raise(new JoinRequestCreated(Id, request.Id, userId));
        return request;
    }

    public Result Withdraw(Guid requestId, Guid userId, DateTime now)
    {
        var request = _requests.FirstOrDefault(r => r.Id == requestId && r.ApplicantId == userId);
        if (request is null)
            return OpeningErrors.RequestNotFound;

        if (request.Status != JoinRequestStatus.Pending)
            return OpeningErrors.RequestNotPending;

        request.Respond(JoinRequestStatus.Withdrawn, null, null, now);
        return Result.Success();
    }

    /// <summary>
    /// Marks the request accepted and takes a seat. The handler then adds the member to the project or team, which
    /// raises the join event. When the last seat goes, the other pending requests are rejected.
    /// </summary>
    public Result<JoinRequest> Accept(OpeningScope scope, Guid actorId, Guid requestId, DateTime now)
    {
        if (!scope.CanManage(actorId))
            return OpeningErrors.NotAllowed;

        var request = _requests.FirstOrDefault(r => r.Id == requestId);
        if (request is null)
            return OpeningErrors.RequestNotFound;

        if (request.Status != JoinRequestStatus.Pending)
            return OpeningErrors.RequestNotPending;

        if (Status != OpeningStatus.Open)
            return OpeningErrors.NotOpen;

        request.Respond(JoinRequestStatus.Accepted, actorId, null, now);
        FilledSeats++;
        FollowSeats(now);
        return request;
    }

    public Result Reject(OpeningScope scope, Guid actorId, Guid requestId, string? reason, DateTime now)
    {
        if (!scope.CanManage(actorId))
            return OpeningErrors.NotAllowed;

        var request = _requests.FirstOrDefault(r => r.Id == requestId);
        if (request is null)
            return OpeningErrors.RequestNotFound;

        if (request.Status != JoinRequestStatus.Pending)
            return OpeningErrors.RequestNotPending;

        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        request.Respond(JoinRequestStatus.Rejected, actorId, reason, now);
        Raise(new JoinRequestRejected(Id, request.Id, request.ApplicantId, actorId, reason));
        return Result.Success();
    }

    /// <summary>
    /// Rejects the applicant's pending request without a reason, an event or a notification (used when a manager of
    /// the host blocks the applicant, or the other way around). False when there was nothing pending.
    /// </summary>
    public bool RejectQuietly(Guid applicantId, DateTime now)
    {
        var request = PendingRequestOf(applicantId);
        if (request is null)
            return false;

        request.Respond(JoinRequestStatus.Rejected, null, null, now);
        return true;
    }

    /// <summary>The project or team was deleted: close and reject what is pending, with <paramref name="reason"/>.</summary>
    public void CloseForDeletedHost(string reason, DateTime now)
    {
        if (Status != OpeningStatus.Closed)
            CloseAndRejectPending(reason, now);
    }

    private static Result<Opening> Create(OpeningScope scope, Guid actorId, OpeningDetails details, DateTime now, Action<Opening> setHost)
    {
        if (!scope.CanManage(actorId))
            return OpeningErrors.NotAllowed;

        if (scope.HostBlocker is { } blocked)
            return blocked;

        if (details.ClosesAt <= now)
            return OpeningErrors.ClosesInPast;

        var opening = new Opening { CreatedById = actorId, Status = OpeningStatus.Open };
        setHost(opening);
        opening.SetDetails(details);
        return opening;
    }

    private void FollowSeats(DateTime now)
    {
        if (FilledSeats >= Seats)
        {
            if (Status != OpeningStatus.Filled)
            {
                Status = OpeningStatus.Filled;
                RejectPending(FilledReason, now);
            }
        }
        else
        {
            Status = OpeningStatus.Open;
        }
    }

    private void CloseAndRejectPending(string reason, DateTime now)
    {
        Status = OpeningStatus.Closed;
        ClosedAt = now;
        RejectPending(reason, now);
    }

    private void RejectPending(string reason, DateTime now)
    {
        foreach (var request in _requests.Where(r => r.Status == JoinRequestStatus.Pending))
        {
            request.Respond(JoinRequestStatus.Rejected, null, reason, now);
            Raise(new JoinRequestRejected(Id, request.Id, request.ApplicantId, null, reason));
        }
    }

    private void SetDetails(OpeningDetails details)
    {
        Title = string.Join(' ', details.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Description = string.IsNullOrWhiteSpace(details.Description) ? null : details.Description.Trim();
        Seats = details.Seats;
        ClosesAt = details.ClosesAt;

        var wanted = details.SkillIds.ToHashSet();
        _skills.RemoveAll(s => !wanted.Contains(s.SkillId));
        foreach (var skillId in wanted.Where(id => _skills.All(s => s.SkillId != id)))
            _skills.Add(new OpeningSkill(Id, skillId));
    }
}

/// <summary>A catalog skill an opening asks for.</summary>
public sealed class OpeningSkill
{
    private OpeningSkill() { }

    internal OpeningSkill(Guid openingId, Guid skillId)
    {
        OpeningId = openingId;
        SkillId = skillId;
    }

    public Guid OpeningId { get; private set; }
    public Guid SkillId { get; private set; }

    /// <summary>Used when an admin merges the skill into another one.</summary>
    public static OpeningSkill Create(Guid openingId, Guid skillId) => new(openingId, skillId);
}

/// <summary>A user's request to fill an opening. Kept after it is answered, for history and re-applying.</summary>
public sealed class JoinRequest : Entity
{
    private JoinRequest() { }

    public Guid OpeningId { get; private set; }
    public Guid ApplicantId { get; private set; }
    public string? Message { get; private set; }
    public JoinRequestStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? RespondedAt { get; private set; }

    /// <summary>The manager who accepted or rejected it; null for automatic rejections and withdrawals.</summary>
    public Guid? RespondedById { get; private set; }

    public string? RejectionReason { get; private set; }

    internal static JoinRequest Create(Guid openingId, Guid applicantId, string? message, DateTime now) =>
        new()
        {
            OpeningId = openingId,
            ApplicantId = applicantId,
            Message = string.IsNullOrWhiteSpace(message) ? null : message.Trim(),
            Status = JoinRequestStatus.Pending,
            CreatedAt = now
        };

    internal void Respond(JoinRequestStatus status, Guid? respondedById, string? reason, DateTime now)
    {
        Status = status;
        RespondedById = respondedById;
        RejectionReason = reason;
        RespondedAt = now;
    }
}
