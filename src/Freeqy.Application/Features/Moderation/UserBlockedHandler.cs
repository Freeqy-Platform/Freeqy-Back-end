using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Common;
using Freeqy.Domain.Endorsements;
using Freeqy.Domain.Moderation;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Moderation;

/// <summary>
/// After a block is saved, quietly (no events, no notifications) cleans up what was pending between the two users, in
/// one SaveChanges:
/// <list type="bullet">
/// <item>pending team and project invitations where one invited the other are cancelled;</item>
/// <item>pending join requests from either of them on openings whose host (project or team) the other manages are rejected, without a reason;</item>
/// <item>pending endorsements between them are deleted (accepted ones stay; public views hide them while the block lasts).</item>
/// </list>
/// Shared memberships aren't touched. A failure is logged, not thrown (the block itself is saved), and the unsaved
/// changes are dropped from the shared DbContext.
/// </summary>
public sealed class UserBlockedHandler(IApplicationDbContext db, TimeProvider timeProvider, ILogger<UserBlockedHandler> logger)
    : Mediator.INotificationHandler<UserBlocked>
{
    public async ValueTask Handle(UserBlocked e, CancellationToken cancellationToken)
    {
        List<Action> undo = [];
        try
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var (a, b) = (e.BlockerId, e.BlockedId);

            // Invitations either way
            var teams = await db.Teams
                .Where(t => db.TeamInvitations.Any(i => i.TeamId == t.Id && i.Status == InvitationStatus.Pending && i.ExpiresAt > now &&
                    (i.InvitedById == a && i.InviteeId == b || i.InvitedById == b && i.InviteeId == a)))
                .Include(t => t.Invitations.Where(i => i.Status == InvitationStatus.Pending))
                .ToListAsync(cancellationToken);
            foreach (var team in teams)
            {
                team.CancelInvitationsBetween(a, b, now);
                undo.AddRange(team.Invitations.Select(i => (Action)(() => db.TeamInvitations.Entry(i).State = EntityState.Detached)));
            }

            var projects = await db.Projects
                .Where(p => db.ProjectInvitations.Any(i => i.ProjectId == p.Id && i.Status == InvitationStatus.Pending && i.ExpiresAt > now &&
                    (i.InvitedById == a && i.InviteeId == b || i.InvitedById == b && i.InviteeId == a)))
                .Include(p => p.Invitations.Where(i => i.Status == InvitationStatus.Pending))
                .ToListAsync(cancellationToken);
            foreach (var project in projects)
            {
                project.CancelInvitationsBetween(a, b, now);
                undo.AddRange(project.Invitations.Select(i => (Action)(() => db.ProjectInvitations.Entry(i).State = EntityState.Detached)));
            }

            // Join requests from one on openings the other manages
            undo.AddRange(await RejectRequestsAsync(applicantId: b, managerId: a, now, cancellationToken));
            undo.AddRange(await RejectRequestsAsync(applicantId: a, managerId: b, now, cancellationToken));

            // Pending endorsements either way
            var endorsements = await db.Endorsements
                .Where(x => x.Status == EndorsementStatus.Pending &&
                            (x.AuthorId == a && x.EndorsedUserId == b || x.AuthorId == b && x.EndorsedUserId == a))
                .ToListAsync(cancellationToken);
            db.Endorsements.RemoveRange(endorsements);
            undo.AddRange(endorsements.Select(x => (Action)(() => db.Endorsements.Entry(x).State = EntityState.Detached)));

            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Don't leave half-done changes in the shared DbContext for the next SaveChanges to pick up
            foreach (var detach in undo)
                detach();

            logger.LogError(ex, "Block cleanup failed for {Event}", e);
        }
    }

    private async Task<List<Action>> RejectRequestsAsync(Guid applicantId, Guid managerId, DateTime now, CancellationToken cancellationToken)
    {
        // Projects the manager runs: Owner/Lead members, the owning user, or the owning team's Owner/Admins
        var managedProjects = db.Projects.Where(p =>
            p.OwnerUserId == managerId ||
            db.ProjectMembers.Any(m => m.ProjectId == p.Id && m.UserId == managerId && (m.Role == ProjectRole.Owner || m.Role == ProjectRole.Lead)) ||
            db.TeamMembers.Any(m => m.TeamId == p.OwnerTeamId && m.UserId == managerId && (m.Role == TeamRole.Owner || m.Role == TeamRole.Admin)))
            .Select(p => p.Id);
        var managedTeams = db.TeamMembers
            .Where(m => m.UserId == managerId && (m.Role == TeamRole.Owner || m.Role == TeamRole.Admin))
            .Select(m => m.TeamId);

        var openings = await db.Openings
            .Where(o => db.JoinRequests.Any(r => r.OpeningId == o.Id && r.ApplicantId == applicantId && r.Status == JoinRequestStatus.Pending) &&
                        (o.ProjectId != null && managedProjects.Contains(o.ProjectId.Value) ||
                         o.TeamId != null && managedTeams.Contains(o.TeamId.Value)))
            .Include(o => o.Requests.Where(r => r.ApplicantId == applicantId && r.Status == JoinRequestStatus.Pending))
            .ToListAsync(cancellationToken);

        List<Action> undo = [];
        foreach (var opening in openings)
        {
            opening.RejectQuietly(applicantId, now);
            undo.AddRange(opening.Requests.Select(r => (Action)(() => db.JoinRequests.Entry(r).State = EntityState.Detached)));
        }

        return undo;
    }
}
