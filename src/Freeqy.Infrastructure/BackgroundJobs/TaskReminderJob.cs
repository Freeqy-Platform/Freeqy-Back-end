using Freeqy.Application.Features.Kanban;
using Freeqy.Application.Features.Milestones;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeqy.Infrastructure.BackgroundJobs;

/// <summary>
/// Every <see cref="TaskOptions.ReminderIntervalMinutes"/>, sends the reminders of open tasks due within
/// <see cref="TaskOptions.ReminderHoursBefore"/> (see <see cref="SendTaskRemindersCommand"/>), and the same for
/// unapproved milestones (<see cref="SendMilestoneRemindersCommand"/>).
/// </summary>
internal sealed class TaskReminderJob(
    IServiceScopeFactory scopeFactory,
    IOptions<TaskOptions> options,
    TimeProvider timeProvider,
    ILogger<TaskReminderJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RemindersEnabled)
            return;

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.ReminderIntervalMinutes));
        using var timer = new PeriodicTimer(interval, timeProvider);

        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                var sent = await sender.Send(new SendTaskRemindersCommand(), stoppingToken);

                if (sent.IsSuccess && sent.Value > 0)
                    logger.LogInformation("Sent due-date reminders for {Count} tasks", sent.Value);

                var milestones = await sender.Send(new SendMilestoneRemindersCommand(), stoppingToken);
                if (milestones.IsSuccess && milestones.Value > 0)
                    logger.LogInformation("Sent due-date reminders for {Count} milestones", milestones.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sending task reminders failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
