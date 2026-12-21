using Freeqy.Application.Features.Account;
using Mediator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeqy.Infrastructure.BackgroundJobs;

/// <summary>
/// Runs the account deletions whose grace period ended, every <c>Account:DeletionJobIntervalMinutes</c> (default 60), in
/// batches of <c>Account:DeletionJobBatchSize</c> (default 50). Turned off with <c>Account:DeletionJobEnabled=false</c>.
/// See <see cref="DeleteAccountCommand"/> for what is deleted.
/// </summary>
internal sealed class AccountDeletionJob(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<AccountDeletionJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Account:DeletionJobEnabled", true))
            return;

        var interval = TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue("Account:DeletionJobIntervalMinutes", 60)));
        var batchSize = Math.Max(1, configuration.GetValue("Account:DeletionJobBatchSize", 50));
        using var timer = new PeriodicTimer(interval, timeProvider);

        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                var deleted = await sender.Send(new ProcessDueAccountDeletionsCommand(BatchSize: batchSize), stoppingToken);

                if (deleted.IsSuccess && deleted.Value > 0)
                    logger.LogInformation("Deleted {Count} accounts whose grace period ended", deleted.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Account deletion run failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
