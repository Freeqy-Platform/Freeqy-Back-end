using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Activities;
using Freeqy.Domain.Common;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Legal;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Notifications;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Account;

// ---------- Response ----------

public sealed record ExportAccount(string? Email, bool EmailConfirmed, string? PhoneNumber, IReadOnlyList<string> Roles, DateTime CreatedAt, DateTime? DeletionScheduledFor);

public sealed record ExportTeamMembership(Guid TeamId, string TeamName, TeamRole Role, DateTime JoinedAt);

public sealed record ExportProjectMembership(Guid ProjectId, string ProjectName, ProjectRole Role, DateTime JoinedAt);

public sealed record ExportSupervision(Guid ProjectId, string ProjectName, DateTime JoinedAt);

public sealed record ExportTask(Guid TaskId, Guid ProjectId, string Title, TaskItemStatus Status, TaskPriority Priority, DateTime? DueDate, DateTime? CompletedAt);

/// <summary>The other person is named by id and username only (never their email or phone).</summary>
public sealed record ExportEndorsement(
    Guid Id, Guid ProjectId, Guid AuthorId, string? AuthorUserName, Guid EndorsedUserId, string? EndorsedUserName,
    EndorserRole AuthorRole, string Text, EndorsementStatus Status, DateTime CreatedAt);

public sealed record ExportMessage(Guid Id, Guid ConversationId, string? Content, DateTime SentAt, DateTime? EditedAt);

public sealed record ExportActivity(Guid Id, Guid ProjectId, ActivityType Type, string? Title, string? Detail, DateTime OccurredAt);

public sealed record ExportReport(Guid Id, ReportTargetType TargetType, Guid TargetId, ReportReason Reason, string? Details, ReportStatus Status, DateTime CreatedAt);

public sealed record ExportBlock(Guid UserId, string? UserName, DateTime CreatedAt);

public sealed record ExportLegalAcceptance(LegalDocumentType Type, int Version, DateTime AcceptedAt, string? IpAddress);

public sealed record ExportNotification(Guid Id, NotificationType Type, string Title, string? Body, DateTime OccurredAt, DateTime? ReadAt);

/// <summary>A file they uploaded, with a signed download link valid for <see cref="AccountExportRules.FileLinkLifetime"/>.</summary>
public sealed record ExportFile(string Source, Guid? ProjectId, Guid? ConversationId, string FileName, string ContentType, long? SizeBytes, DateTime CreatedAt, string DownloadUrl);

public sealed record AccountExportResponse(
    DateTime ExportedAt,
    PublicProfileResponse Profile,
    ExportAccount Account,
    IReadOnlyList<ExportTeamMembership> Teams,
    IReadOnlyList<ExportProjectMembership> Projects,
    IReadOnlyList<ExportSupervision> SupervisedProjects,
    IReadOnlyList<ExportTask> AssignedTasks,
    IReadOnlyList<ExportEndorsement> EndorsementsGiven,
    IReadOnlyList<ExportEndorsement> EndorsementsReceived,
    IReadOnlyList<ExportMessage> Messages,
    IReadOnlyList<ExportActivity> Activity,
    IReadOnlyList<ExportReport> ReportsFiled,
    IReadOnlyList<ExportBlock> Blocks,
    IReadOnlyList<ExportLegalAcceptance> TermsAcceptances,
    IReadOnlyList<ExportNotification> Notifications,
    IReadOnlyList<ExportFile> Files);

public static class AccountExportRules
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan FileLinkLifetime = TimeSpan.FromHours(24);
    public const int MaxMessages = 10_000;
    public const int MaxActivity = 5_000;
    public const int MaxNotifications = 1_000;
    public const int MaxFiles = 1_000;
}

/// <summary>
/// Remembers the last export per user in memory (no schema change). Per API instance: with several instances behind a
/// load balancer a user could export once per instance per hour, which is acceptable for a rate limit.
/// </summary>
internal static class ExportThrottle
{
    private static readonly Dictionary<Guid, DateTime> LastExport = [];
    private static readonly Lock Gate = new();

    public static bool TryReserve(Guid userId, DateTime now)
    {
        lock (Gate)
        {
            if (LastExport.TryGetValue(userId, out var last) && now - last < AccountExportRules.MinInterval)
                return false;

            // Keep the map small
            if (LastExport.Count > 10_000)
            {
                foreach (var stale in LastExport.Where(kv => now - kv.Value >= AccountExportRules.MinInterval).Select(kv => kv.Key).ToList())
                    LastExport.Remove(stale);
            }

            LastExport[userId] = now;
            return true;
        }
    }

    public static void Release(Guid userId, DateTime reservedAt)
    {
        lock (Gate)
        {
            if (LastExport.TryGetValue(userId, out var last) && last == reservedAt)
                LastExport.Remove(userId);
        }
    }
}

// ---------- Query ----------

/// <summary>Everything the platform keeps about the caller, as one JSON document. Once an hour per user (409 sooner).</summary>
public sealed record ExportMyDataQuery : IQuery<AccountExportResponse>;

public sealed class ExportMyDataQueryHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    UserManager<User> userManager,
    IFileStorage fileStorage,
    TimeProvider timeProvider) : IQueryHandler<ExportMyDataQuery, AccountExportResponse>
{
    public async ValueTask<Result<AccountExportResponse>> Handle(ExportMyDataQuery query, CancellationToken cancellationToken)
    {
        var me = currentUser.Id!.Value;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var user = await db.Users.AsNoTracking()
            .WithProfileSections()
            .FirstOrDefaultAsync(u => u.Id == me && u.AccountDeletedAt == null, cancellationToken);
        if (user is null)
            return UserErrors.NotFound;

        if (!ExportThrottle.TryReserve(me, now))
            return UserErrors.ExportTooSoon;

        try
        {
            return await BuildAsync(user, now, cancellationToken);
        }
        catch
        {
            ExportThrottle.Release(me, now);
            throw;
        }
    }

    private async Task<AccountExportResponse> BuildAsync(User user, DateTime now, CancellationToken cancellationToken)
    {
        var me = user.Id;
        var profile = await ProfileReader.BuildAsync(db, user, includePendingSkills: true, cancellationToken);
        var roles = await userManager.GetRolesAsync(user);

        var teams = await db.TeamMembers.AsNoTracking()
            .Where(m => m.UserId == me)
            .OrderBy(m => m.JoinedAt)
            .Join(db.Teams, m => m.TeamId, t => t.Id, (m, t) => new ExportTeamMembership(t.Id, t.Name, m.Role, m.JoinedAt))
            .ToListAsync(cancellationToken);

        var projects = await db.ProjectMembers.AsNoTracking()
            .Where(m => m.UserId == me)
            .OrderBy(m => m.JoinedAt)
            .Join(db.Projects, m => m.ProjectId, p => p.Id, (m, p) => new ExportProjectMembership(p.Id, p.Name, m.Role, m.JoinedAt))
            .ToListAsync(cancellationToken);

        var supervised = await db.ProjectSupervisors.AsNoTracking()
            .Where(s => s.UserId == me)
            .OrderBy(s => s.JoinedAt)
            .Join(db.Projects, s => s.ProjectId, p => p.Id, (s, p) => new ExportSupervision(p.Id, p.Name, s.JoinedAt))
            .ToListAsync(cancellationToken);

        var tasks = await db.TaskAssignees.AsNoTracking()
            .Where(a => a.UserId == me)
            .Join(db.TaskItems, a => a.TaskId, t => t.Id, (_, t) => t)
            .OrderBy(t => t.CreatedAt)
            .Select(t => new ExportTask(t.Id, t.ProjectId, t.Title, t.Status, t.Priority, t.DueDate, t.CompletedAt))
            .ToListAsync(cancellationToken);

        var endorsements = await db.Endorsements.AsNoTracking()
            .Where(e => e.AuthorId == me || e.EndorsedUserId == me)
            .OrderBy(e => e.CreatedAt)
            .Select(e => new ExportEndorsement(
                e.Id, e.ProjectId,
                e.AuthorId, db.Users.Where(u => u.Id == e.AuthorId).Select(u => u.UserName).FirstOrDefault(),
                e.EndorsedUserId, db.Users.Where(u => u.Id == e.EndorsedUserId).Select(u => u.UserName).FirstOrDefault(),
                e.AuthorRole, e.Text, e.Status, e.CreatedAt))
            .ToListAsync(cancellationToken);

        var messages = await db.Messages.AsNoTracking()
            .Where(m => m.SenderId == me && m.DeletedAt == null)
            .OrderByDescending(m => m.SentAt)
            .Take(AccountExportRules.MaxMessages)
            .Select(m => new ExportMessage(m.Id, m.ConversationId, m.Content, m.SentAt, m.EditedAt))
            .ToListAsync(cancellationToken);

        var activity = await db.ActivityEntries.AsNoTracking()
            .Where(a => a.ActorId == me)
            .OrderByDescending(a => a.OccurredAt)
            .Take(AccountExportRules.MaxActivity)
            .Select(a => new ExportActivity(a.Id, a.ProjectId, a.Type, a.Title, a.Detail, a.OccurredAt))
            .ToListAsync(cancellationToken);

        var reports = await db.Reports.AsNoTracking()
            .Where(r => r.ReporterId == me)
            .OrderBy(r => r.CreatedAt)
            .Select(r => new ExportReport(r.Id, r.TargetType, r.TargetId, r.Reason, r.Details, r.Status, r.CreatedAt))
            .ToListAsync(cancellationToken);

        // Only the blocks they made: a block against them isn't shown to them anywhere else either
        var blocks = await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == me)
            .OrderBy(b => b.CreatedAt)
            .Select(b => new ExportBlock(b.BlockedId, db.Users.Where(u => u.Id == b.BlockedId).Select(u => u.UserName).FirstOrDefault(), b.CreatedAt))
            .ToListAsync(cancellationToken);

        var acceptances = await db.LegalAcceptances.AsNoTracking()
            .Where(a => a.UserId == me)
            .OrderBy(a => a.AcceptedAt)
            .Select(a => new ExportLegalAcceptance(a.Type, a.Version, a.AcceptedAt, a.IpAddress))
            .ToListAsync(cancellationToken);

        var notifications = await db.Notifications.AsNoTracking()
            .Where(n => n.RecipientId == me)
            .OrderByDescending(n => n.OccurredAt)
            .Take(AccountExportRules.MaxNotifications)
            // A message notification's body previews someone else's message: only the user's own messages are exported
            .Select(n => new ExportNotification(n.Id, n.Type, n.Title, n.Type == NotificationType.NewMessage ? null : n.Body, n.OccurredAt, n.ReadAt))
            .ToListAsync(cancellationToken);

        var files = await BuildFilesAsync(me, now, cancellationToken);

        return new AccountExportResponse(
            now,
            profile,
            new ExportAccount(user.Email, user.EmailConfirmed, user.PhoneNumber, roles.Order().ToList(), user.CreatedAt, user.DeletionScheduledFor),
            teams,
            projects,
            supervised,
            tasks,
            endorsements.Where(e => e.AuthorId == me).ToList(),
            endorsements.Where(e => e.EndorsedUserId == me).ToList(),
            messages,
            activity,
            reports,
            blocks,
            acceptances,
            notifications,
            files);
    }

    private async Task<List<ExportFile>> BuildFilesAsync(Guid me, DateTime now, CancellationToken cancellationToken)
    {
        var expiresAt = new DateTimeOffset(now + AccountExportRules.FileLinkLifetime, TimeSpan.Zero);

        var resources = await db.ProjectResources.AsNoTracking()
            .Where(r => r.CreatedById == me && r.StorageKey != null)
            .OrderByDescending(r => r.CreatedAt)
            .Take(AccountExportRules.MaxFiles)
            .Select(r => new { r.ProjectId, r.StorageKey, r.FileName, r.ContentType, r.SizeBytes, r.CreatedAt })
            .ToListAsync(cancellationToken);

        var taskFiles = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.UploadedById == me)
            .OrderByDescending(a => a.CreatedAt)
            .Take(AccountExportRules.MaxFiles)
            .Select(a => new { a.ProjectId, a.StorageKey, a.FileName, a.ContentType, a.SizeBytes, a.CreatedAt })
            .ToListAsync(cancellationToken);

        var messageFiles = await db.MessageAttachments.AsNoTracking()
            .Where(a => a.UploadedById == me)
            .OrderByDescending(a => a.CreatedAt)
            .Take(AccountExportRules.MaxFiles)
            .Select(a => new { a.ConversationId, a.StorageKey, a.FileName, a.ContentType, a.SizeBytes, a.CreatedAt })
            .ToListAsync(cancellationToken);

        var name = (string? fileName) => string.IsNullOrWhiteSpace(fileName) ? "file" : fileName;

        return resources
            .Select(r => new ExportFile("ProjectResource", r.ProjectId, null, name(r.FileName), r.ContentType ?? "application/octet-stream", r.SizeBytes, r.CreatedAt,
                fileStorage.GetDownloadUrl(r.StorageKey!, name(r.FileName), expiresAt)))
            .Concat(taskFiles.Select(a => new ExportFile("TaskAttachment", a.ProjectId, null, a.FileName, a.ContentType, a.SizeBytes, a.CreatedAt,
                fileStorage.GetDownloadUrl(a.StorageKey, a.FileName, expiresAt))))
            .Concat(messageFiles.Select(a => new ExportFile("MessageAttachment", null, a.ConversationId, a.FileName, a.ContentType, a.SizeBytes, a.CreatedAt,
                fileStorage.GetDownloadUrl(a.StorageKey, a.FileName, expiresAt))))
            .ToList();
    }
}
