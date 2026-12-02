using Freeqy.Application.Features.Meetings;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeqy.Infrastructure.BackgroundJobs;

/// <summary>
/// Every <see cref="MeetingOptions.ReminderIntervalMinutes"/>, sends the reminders of meetings that start within
/// <see cref="MeetingOptions.ReminderMinutesBefore"/> (see <see cref="SendMeetingRemindersCommand"/>).
/// </summary>
internal sealed class MeetingReminderJob(
    IServiceScopeFactory scopeFactory,
    IOptions<MeetingOptions> options,
    TimeProvider timeProvider,
    ILogger<MeetingReminderJob> logger) : BackgroundService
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
                var sent = await sender.Send(new SendMeetingRemindersCommand(), stoppingToken);

                if (sent.IsSuccess && sent.Value > 0)
                    logger.LogInformation("Sent reminders for {Count} meetings", sent.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sending meeting reminders failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
