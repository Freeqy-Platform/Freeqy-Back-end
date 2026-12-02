using Freeqy.Application.Features.Notifications;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeqy.Infrastructure.BackgroundJobs;

/// <summary>
/// Deletes expired notifications every <see cref="NotificationOptions.CleanupIntervalMinutes"/> (see
/// <see cref="DeleteExpiredNotificationsCommand"/> for the rules). Replaces the legacy NotificationCleanupJob.
/// </summary>
internal sealed class NotificationCleanupJob(
    IServiceScopeFactory scopeFactory,
    IOptions<NotificationOptions> options,
    TimeProvider timeProvider,
    ILogger<NotificationCleanupJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.CleanupEnabled)
            return;

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.CleanupIntervalMinutes));
        using var timer = new PeriodicTimer(interval, timeProvider);

        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                var deleted = await sender.Send(new DeleteExpiredNotificationsCommand(), stoppingToken);

                if (deleted.IsSuccess && deleted.Value > 0)
                    logger.LogInformation("Deleted {Count} expired notifications", deleted.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Notification cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
