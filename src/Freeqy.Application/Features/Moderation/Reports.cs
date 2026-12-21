using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Features.Endorsements;
using Freeqy.Application.Features.Projects;
using Freeqy.Application.Features.Teams;
using Freeqy.Domain.Common;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Showcases;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Moderation;

/// <summary>
/// A report as its reporter sees it. Never the admin's note, the action taken, the reviewer or the target's owner.
/// </summary>
public sealed record MyReportResponse(
    Guid Id,
    ReportTargetType TargetType,
    Guid TargetId,
    ReportReason Reason,
    string? Details,
    ReportStatus Status,
    DateTime CreatedAt,
    DateTime? ClosedAt);

// ---------- Create ----------

/// <summary>
/// Flags a user, project, team, message, endorsement or showcase (by project id) for the admins. The reporter must be
/// able to see the target (else 404); reporting yourself or your own content is 400; one open report per reporter and
/// target (409). Nobody is notified.
/// </summary>
public sealed record CreateReportCommand(ReportTargetType TargetType, Guid TargetId, ReportReason Reason, string? Details) : ICommand<Guid>;

internal sealed class CreateReportCommandValidator : AbstractValidator<CreateReportCommand>
{
    public CreateReportCommandValidator()
    {
        RuleFor(x => x.TargetType).IsInEnum();
        RuleFor(x => x.TargetId).NotEmpty();
        RuleFor(x => x.Reason).IsInEnum();
        RuleFor(x => x.Details).MaximumLength(Report.DetailsMaxLength);
    }
}

public sealed class CreateReportCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<CreateReportCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(CreateReportCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var target = await ReportTargets.ResolveAsync(db, command.TargetType, command.TargetId, userId, cancellationToken);
        if (target is null)
            return ReportErrors.TargetNotFound;

        var report = Report.Create(
            userId, command.TargetType, command.TargetId, target.OwnerId, command.Reason, command.Details, target.Snapshot,
            timeProvider.GetUtcNow().UtcDateTime);
        if (report.IsFailure)
            return report.Error;

        if (await db.Reports.AnyAsync(r => r.ReporterId == userId && r.TargetType == command.TargetType && r.TargetId == command.TargetId &&
                                           (r.Status == ReportStatus.Open || r.Status == ReportStatus.InReview), cancellationToken))
            return ReportErrors.AlreadyReported;

        db.Reports.Add(report.Value);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique filtered index caught a concurrent duplicate
            return ReportErrors.AlreadyReported;
        }

        return report.Value.Id;
    }
}

// ---------- Mine ----------

/// <summary>The caller's own reports, newest first.</summary>
public sealed record ListMyReportsQuery(ReportStatus? Status = null, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<MyReportResponse>>;

internal sealed class ListMyReportsQueryValidator : AbstractValidator<ListMyReportsQuery>
{
    public ListMyReportsQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListMyReportsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMyReportsQuery, PagedResponse<MyReportResponse>>
{
    public async ValueTask<Result<PagedResponse<MyReportResponse>>> Handle(ListMyReportsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var reports = db.Reports.AsNoTracking().Where(r => r.ReporterId == userId);
        if (query.Status is { } status)
            reports = reports.Where(r => r.Status == status);

        var total = await reports.CountAsync(cancellationToken);
        var items = await reports
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(r => new MyReportResponse(r.Id, r.TargetType, r.TargetId, r.Reason, r.Details, r.Status, r.CreatedAt, r.ClosedAt))
            .ToListAsync(cancellationToken);

        return new PagedResponse<MyReportResponse>(items, query.Page, query.PageSize, total);
    }
}

// ---------- Shared ----------

/// <summary>The reported item's owner and its text at report time.</summary>
internal sealed record ReportTarget(Guid? OwnerId, string? Snapshot);

internal static class ReportTargets
{
    /// <summary>The target, if it exists and <paramref name="userId"/> can see it; otherwise null (404).</summary>
    public static Task<ReportTarget?> ResolveAsync(
        IApplicationDbContext db, ReportTargetType type, Guid targetId, Guid userId, CancellationToken cancellationToken) =>
        type switch
        {
            ReportTargetType.User => UserAsync(db, targetId, cancellationToken),
            ReportTargetType.Project => ProjectAsync(db, targetId, userId, cancellationToken),
            ReportTargetType.Team => TeamAsync(db, targetId, userId, cancellationToken),
            ReportTargetType.Message => MessageAsync(db, targetId, userId, cancellationToken),
            ReportTargetType.Endorsement => EndorsementAsync(db, targetId, userId, cancellationToken),
            ReportTargetType.Showcase => ShowcaseAsync(db, targetId, userId, cancellationToken),
            _ => Task.FromResult<ReportTarget?>(null)
        };

    private static async Task<ReportTarget?> UserAsync(IApplicationDbContext db, Guid targetId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == targetId && u.EmailConfirmed && u.BlockedAt == null)
            .Select(u => new { u.Id, u.FirstName, u.LastName, u.UserName, u.Summary })
            .FirstOrDefaultAsync(cancellationToken);
        if (user is null)
            return null;

        var snapshot = $"{$"{user.FirstName} {user.LastName}".Trim()} (@{user.UserName})";
        if (!string.IsNullOrWhiteSpace(user.Summary))
            snapshot += "\n\n" + user.Summary;
        return new ReportTarget(user.Id, snapshot);
    }

    private static async Task<ReportTarget?> ProjectAsync(IApplicationDbContext db, Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId, cancellationToken);
        if (access is null || !access.Project.IsVisibleTo(access.Actor))
            return null;

        return new ReportTarget(OwnerOf(access), Join(access.Project.Name, access.Project.Description));
    }

    private static async Task<ReportTarget?> TeamAsync(IApplicationDbContext db, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        var team = await db.LoadTeamAsync(teamId, cancellationToken);
        if (team is null || !team.IsVisibleTo(userId))
            return null;

        return new ReportTarget(team.OwnerId, Join(team.Name, team.Description));
    }

    private static async Task<ReportTarget?> MessageAsync(IApplicationDbContext db, Guid messageId, Guid userId, CancellationToken cancellationToken)
    {
        // Participants who left see the conversation up to when they left
        var message = await (
                from m in db.Messages.AsNoTracking()
                join p in db.ConversationParticipants on m.ConversationId equals p.ConversationId
                where m.Id == messageId && m.DeletedAt == null && p.UserId == userId && (p.LeftAt == null || m.SentAt <= p.LeftAt)
                select new { m.SenderId, m.Content })
            .FirstOrDefaultAsync(cancellationToken);

        return message is null ? null : new ReportTarget(message.SenderId, message.Content);
    }

    private static async Task<ReportTarget?> EndorsementAsync(IApplicationDbContext db, Guid endorsementId, Guid userId, CancellationToken cancellationToken)
    {
        var endorsement = await EndorsementQueries.OnLiveProjects(db).AsNoTracking()
            .Where(e => e.Id == endorsementId)
            .Select(e => new { e.AuthorId, e.EndorsedUserId, e.Text })
            .FirstOrDefaultAsync(cancellationToken);
        if (endorsement is null)
            return null;

        var visible = endorsement.AuthorId == userId || endorsement.EndorsedUserId == userId ||
                      await EndorsementQueries.PubliclyShown(db).AnyAsync(e => e.Id == endorsementId, cancellationToken);
        return visible ? new ReportTarget(endorsement.AuthorId, endorsement.Text) : null;
    }

    private static async Task<ReportTarget?> ShowcaseAsync(IApplicationDbContext db, Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId, cancellationToken);
        if (access is null)
            return null;

        var showcase = await db.ProjectShowcases.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .Select(s => new { s.IsPublished, s.Summary, s.Body })
            .FirstOrDefaultAsync(cancellationToken);
        if (showcase is null)
            return null;

        // Members (with the owning team's Owner/Admins) and supervisors see the draft; everyone else only a live one
        var canSeeDraft = access.Actor.Role is not null || access.Actor.IsSupervisor;
        if (!canSeeDraft && !ShowcaseRules.IsLive(showcase.IsPublished, access.Project))
            return null;

        return new ReportTarget(OwnerOf(access), Join(showcase.Summary, showcase.Body));
    }

    private static Guid? OwnerOf(ProjectAccess access) =>
        access.Project.OwnerType == ProjectOwnerType.Team ? access.Team?.OwnerId : access.Project.OwnerUserId;

    private static string? Join(string? first, string? second) =>
        string.Join("\n\n", new[] { first, second }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
