using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Meetings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Application.Features.Meetings;

// ---------- One meeting ----------

/// <summary>Any member of the project or team (invited or not).</summary>
public sealed record GetMeetingQuery(Guid MeetingId) : IQuery<MeetingDetailsResponse>;

public sealed class GetMeetingQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<GetMeetingQuery, MeetingDetailsResponse>
{
    public async ValueTask<Result<MeetingDetailsResponse>> Handle(GetMeetingQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadMeetingAsync(query.MeetingId, userId, cancellationToken) is not ({ } meeting, { } host))
            return MeetingErrors.NotFound;

        if (host.Guard(userId, MeetingErrors.NotFound) is { } denied)
            return denied;

        return await db.ToDetailsAsync(meeting, host, userId, cancellationToken);
    }
}

// ---------- A project's or team's meetings ----------

/// <summary>
/// Meetings of exactly one of <paramref name="ProjectId"/> and <paramref name="TeamId"/>, soonest first. By default
/// the ones that haven't ended; pass <paramref name="From"/> to look back. Cancelled ones only with
/// <paramref name="IncludeCancelled"/>.
/// </summary>
public sealed record ListMeetingsQuery(
    Guid? ProjectId,
    Guid? TeamId,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    bool IncludeCancelled = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<MeetingSummaryResponse>>;

internal sealed class ListMeetingsQueryValidator : AbstractValidator<ListMeetingsQuery>
{
    public ListMeetingsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x).Must(x => x.ProjectId is not null ^ x.TeamId is not null).OverridePropertyName("Host");
        RuleFor(x => x.To).GreaterThan(x => x.From).When(x => x.From is not null && x.To is not null);
    }
}

public sealed class ListMeetingsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListMeetingsQuery, PagedResponse<MeetingSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<MeetingSummaryResponse>>> Handle(ListMeetingsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var (host, notFound) = query.ProjectId is { } projectId
            ? (await db.LoadProjectHostAsync(projectId, userId, cancellationToken), ProjectErrors.NotFound)
            : (await db.LoadTeamHostAsync(query.TeamId!.Value, cancellationToken), TeamErrors.NotFound);
        if (host is null)
            return notFound;

        if (host.Guard(userId, notFound) is { } denied)
            return denied;

        var meetings = host.ProjectId is { } id
            ? db.Meetings.Where(m => m.ProjectId == id)
            : db.Meetings.Where(m => m.TeamId == host.TeamId);

        return await meetings
            .InWindow(query.From, query.To, query.IncludeCancelled, timeProvider.GetUtcNow().UtcDateTime)
            .ToSummaries(db, userId)
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- Mine ----------

/// <summary>Meetings the caller is invited to, across their projects and teams. Same window rules as <see cref="ListMeetingsQuery"/>.</summary>
public sealed record ListMyMeetingsQuery(
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    bool IncludeCancelled = false,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize) : IQuery<PagedResponse<MeetingSummaryResponse>>;

internal sealed class ListMyMeetingsQueryValidator : AbstractValidator<ListMyMeetingsQuery>
{
    public ListMyMeetingsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.To).GreaterThan(x => x.From).When(x => x.From is not null && x.To is not null);
    }
}

public sealed class ListMyMeetingsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : IQueryHandler<ListMyMeetingsQuery, PagedResponse<MeetingSummaryResponse>>
{
    public async ValueTask<Result<PagedResponse<MeetingSummaryResponse>>> Handle(ListMyMeetingsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        // Attendees leave a meeting when they leave its project or team; the host check covers deleted ones
        return await db.Meetings
            .Where(m => m.Attendees.Any(a => a.UserId == userId) &&
                        (db.Projects.Any(p => p.Id == m.ProjectId) || db.Teams.Any(t => t.Id == m.TeamId)))
            .InWindow(query.From, query.To, query.IncludeCancelled, timeProvider.GetUtcNow().UtcDateTime)
            .ToSummaries(db, userId)
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);
    }
}
