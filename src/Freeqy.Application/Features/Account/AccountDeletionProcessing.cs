using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Email;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Common;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Freeqy.Domain.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Account;

// ---------- Batch (run by the background job) ----------

/// <summary>
/// Deletes up to <paramref name="BatchSize"/> accounts whose grace period ended at <paramref name="Now"/> (the current
/// time when null). Each account runs in its own scope and DbContext, so one failure doesn't stop the others.
/// Returns how many accounts were deleted.
/// </summary>
public sealed record ProcessDueAccountDeletionsCommand(DateTime? Now = null, int BatchSize = 50) : ICommand<int>;

public sealed class ProcessDueAccountDeletionsCommandHandler(
    IApplicationDbContext db,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<ProcessDueAccountDeletionsCommandHandler> logger) : ICommandHandler<ProcessDueAccountDeletionsCommand, int>
{
    public async ValueTask<Result<int>> Handle(ProcessDueAccountDeletionsCommand command, CancellationToken cancellationToken)
    {
        var now = command.Now ?? timeProvider.GetUtcNow().UtcDateTime;

        var batchSize = Math.Clamp(command.BatchSize, 1, 500);
        // Accounts that fail stay due; they are skipped for the rest of this run so they can't starve the others
        var failed = new HashSet<Guid>();
        var deleted = 0;
        for (var page = 0; page < 20; page++)
        {
            var due = await db.Users.AsNoTracking()
                .Where(u => u.DeletionScheduledFor != null && u.DeletionScheduledFor <= now && u.AccountDeletedAt == null)
                .Where(u => !failed.Contains(u.Id))
                .OrderBy(u => u.DeletionScheduledFor)
                .Select(u => u.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            if (due.Count == 0)
                break;

            foreach (var userId in due)
            {
                if (!await TryDeleteAsync(userId, now, cancellationToken))
                    failed.Add(userId);
                else
                    deleted++;
            }
        }

        return deleted;
    }

    private async Task<bool> TryDeleteAsync(Guid userId, DateTime now, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var sender = scope.ServiceProvider.GetRequiredService<Mediator.ISender>();
            var result = await sender.Send(new DeleteAccountCommand(userId, now), cancellationToken);
            return result.IsSuccess && result.Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Deleting account {UserId} failed; it is retried on the next run", userId);
            return false;
        }
    }
}

// ---------- One account ----------

/// <summary>
/// Runs a due deletion for one user (internal: sent by <see cref="ProcessDueAccountDeletionsCommand"/>, no endpoint).
/// Returns false when nothing was done (not due, already deleted, or the user owns a project or team again).
/// <para>Deleted: profile sections, skills, photo and banner files, refresh tokens, Identity logins/claims/tokens/roles,
/// notifications they received or caused (their name is in the text) and preferences, blocks both ways, endorsements written by or about them, pending join requests,
/// pending team/project invitations they received or sent, pending supervisor invitations to their email or sent by them, portfolio
/// settings (hidden projects). Team and project memberships and supervisor roles end (through the domain, so channels,
/// meetings and boards sync).</para>
/// <para>Kept and shown as "Deleted user" (the row is anonymized): messages, activity entries, tasks and comments, files
/// they uploaded to projects, meetings they organized, reports they filed, reports about them, terms acceptances (without the IP address).</para>
/// <para>An account that owns a project or team when it falls due has its deletion cancelled and is told by email.</para>
/// </summary>
public sealed record DeleteAccountCommand(Guid UserId, DateTime Now) : ICommand<bool>;

public sealed class DeleteAccountCommandHandler(
    IApplicationDbContext db,
    IFileStorage fileStorage,
    IEmailService emailService,
    ILogger<DeleteAccountCommandHandler> logger) : ICommandHandler<DeleteAccountCommand, bool>
{
    public async ValueTask<Result<bool>> Handle(DeleteAccountCommand command, CancellationToken cancellationToken)
    {
        var (userId, now) = (command.UserId, command.Now);

        var user = await db.Users
            .WithProfileSections()
            .Include(u => u.Skills)
            .Include(u => u.RefreshTokens)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.IsDeleted || !user.IsDeletionPending || user.DeletionScheduledFor > now)
            return false;

        if (await AccountDeletionRules.OwnsProjectsOrTeamsAsync(db, userId, cancellationToken))
        {
            // Cancelled rather than retried forever: the user is told and can ask again after handing things over
            logger.LogWarning("Account {UserId} is due for deletion but owns a project or team; deletion cancelled", userId);
            user.CancelDeletion();
            await db.SaveChangesAsync(cancellationToken);
            try
            {
                await emailService.SendAccountDeletionCancelledAsync(user, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sending the deletion-cancelled email to {UserId} failed", userId);
            }
            return false;
        }

        // Memberships end through the domain so the membership events sync channels, meetings and boards
        await EndMembershipsAsync(userId, cancellationToken);

        var (email, firstName) = (user.Email, user.FirstName);
        var normalizedEmail = user.NormalizedEmail;
        var storageKeys = user.Anonymize(now);

        // Bulk deletes and the anonymized row commit together: a failed or lost run leaves the account untouched.
        // The row's concurrency stamp makes SaveChanges fail if the user cancelled meanwhile.
        await db.ExecuteInTransactionAsync(ct => DeleteRelatedRowsAndSaveAsync(userId, normalizedEmail, ct), cancellationToken);

        foreach (var key in storageKeys)
        {
            try
            {
                await fileStorage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Deleting file {Key} of deleted account {UserId} failed", key, userId);
            }
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            try
            {
                await emailService.SendAccountDeletedAsync(email, firstName, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sending the account-deleted email for {UserId} failed", userId);
            }
        }

        logger.LogInformation("Deleted account {UserId}", userId);
        return true;
    }

    private async Task DeleteRelatedRowsAndSaveAsync(Guid userId, string? normalizedEmail, CancellationToken cancellationToken)
    {
        await db.Notifications.Where(n => n.RecipientId == userId || n.ActorId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.NotificationPreferences.Where(p => p.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.UserBlocks.Where(b => b.BlockerId == userId || b.BlockedId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.Endorsements.Where(e => e.AuthorId == userId || e.EndorsedUserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.JoinRequests.Where(r => r.ApplicantId == userId && r.Status == JoinRequestStatus.Pending).ExecuteDeleteAsync(cancellationToken);
        await db.TeamInvitations
            .Where(i => i.Status == InvitationStatus.Pending && (i.InviteeId == userId || i.InvitedById == userId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.ProjectInvitations
            .Where(i => i.Status == InvitationStatus.Pending && (i.InviteeId == userId || i.InvitedById == userId))
            .ExecuteDeleteAsync(cancellationToken);
        await db.SupervisorInvitations
            .Where(i => i.Status == InvitationStatus.Pending &&
                        (i.InvitedById == userId || (normalizedEmail != null && i.NormalizedEmail == normalizedEmail)))
            .ExecuteDeleteAsync(cancellationToken);
        // Kept as proof of what the account agreed to, without the IP address
        await db.LegalAcceptances.Where(a => a.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.IpAddress, (string?)null), cancellationToken);

        await db.PortfolioHiddenProjects.Where(h => h.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.UserRoles.Where(r => r.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.UserLogins.Where(l => l.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.UserClaims.Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.UserTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync(cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task EndMembershipsAsync(Guid userId, CancellationToken cancellationToken)
    {
        var teams = await db.Teams
            .Where(t => t.Members.Any(m => m.UserId == userId))
            .Include(t => t.Members)
            .ToListAsync(cancellationToken);
        foreach (var team in teams)
            team.Leave(userId);

        var projects = await db.Projects
            .Where(p => p.Members.Any(m => m.UserId == userId) || p.Supervisors.Any(s => s.UserId == userId))
            .Include(p => p.Members)
            .Include(p => p.Supervisors)
            .ToListAsync(cancellationToken);
        foreach (var project in projects)
        {
            if (project.IsMember(userId))
                project.Leave(userId);

            if (project.IsSupervisor(userId))
            {
                var owningTeam = project.OwnerTeamId is { } teamId
                    ? teams.FirstOrDefault(t => t.Id == teamId) ??
                      await db.Teams.Include(t => t.Members).FirstOrDefaultAsync(t => t.Id == teamId, cancellationToken)
                    : null;
                if (project.OwnerTeamId is null || owningTeam is not null)
                    project.RemoveSupervisor(project.ActorFor(userId, owningTeam), userId);
            }
        }
    }
}
