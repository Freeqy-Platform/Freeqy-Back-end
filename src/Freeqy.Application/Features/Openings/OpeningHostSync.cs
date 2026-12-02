using Freeqy.Application.Abstractions.Data;
using Freeqy.Domain.Openings;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Openings;

/// <summary>
/// A deleted project or team closes its openings and rejects their pending requests (the applicants are notified
/// through <see cref="JoinRequestRejected"/>). A failure is logged, not thrown: the deletion is already committed.
/// </summary>
public sealed class OpeningHostHandler(IApplicationDbContext db, TimeProvider timeProvider, ILogger<OpeningHostHandler> logger) :
    INotificationHandler<ProjectDeleted>,
    INotificationHandler<TeamDeleted>
{
    public ValueTask Handle(ProjectDeleted notification, CancellationToken cancellationToken) =>
        CloseAll(notification, o => o.ProjectId == notification.ProjectId, "The project was deleted.", cancellationToken);

    public ValueTask Handle(TeamDeleted notification, CancellationToken cancellationToken) =>
        CloseAll(notification, o => o.TeamId == notification.TeamId, "The team was deleted.", cancellationToken);

    private async ValueTask CloseAll(
        object domainEvent, System.Linq.Expressions.Expression<Func<Opening, bool>> ofHost, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var openings = await db.Openings
                .Include(o => o.Requests)
                .Where(ofHost)
                .Where(o => o.Status != OpeningStatus.Closed)
                .ToListAsync(cancellationToken);
            if (openings.Count == 0)
                return;

            openings.ForEach(o => o.CloseForDeletedHost(reason, now));
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Closing openings failed after {Event}", domainEvent);
        }
    }
}
