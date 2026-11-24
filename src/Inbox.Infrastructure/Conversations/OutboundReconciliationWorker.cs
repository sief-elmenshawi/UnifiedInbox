using Inbox.Domain.Enums;
using Inbox.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Inbox.Infrastructure.Conversations;

/// <summary>
/// Settles outbound messages that never got an answer.
///
/// <para>
/// A send stores the message as Pending and then waits for the provider, all inside one request. If
/// the process stops between those two steps - a deploy, a crash, a killed connection - the row
/// stays Pending forever, and an agent reading the thread cannot tell "still sending" from "nobody
/// knows". This worker turns that limbo into an explicit Failed with a reason that says the outcome
/// is unknown, so the thread tells the truth and the agent decides what to do.
/// </para>
///
/// <para>
/// It never resends on its own. The provider may have accepted the message before the process died,
/// and a duplicate is worse than a question.
/// </para>
/// </summary>
public sealed class OutboundReconciliationWorker(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<OutboundReconciliationWorker> logger) : BackgroundService
{
    /// <summary>
    /// How long a send may stay Pending before its answer is considered lost. Comfortably longer
    /// than any provider call, because flipping a genuinely in-flight send to Failed would be its
    /// own kind of lie.
    /// </summary>
    private static readonly TimeSpan PendingOutcomeWindow = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>The reason written when the provider's answer is not known. Constants, because the row outlives the pass.</summary>
    internal const string UnknownOutcomeReason =
        "The send outcome is unknown: the app stopped before the provider answered. Check with the customer before resending.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Outbound reconciliation started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var cutoff = clock.GetUtcNow().UtcDateTime - PendingOutcomeWindow;

                var settled = await db.Messages
                    .Where(x =>
                        x.Direction == MessageDirection.Outbound &&
                        x.DeliveryStatus == DeliveryStatus.Pending &&
                        x.CreatedAtUtc < cutoff)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(x => x.DeliveryStatus, DeliveryStatus.Failed)
                            .SetProperty(x => x.FailureReason, UnknownOutcomeReason),
                        stoppingToken);

                if (settled > 0)
                {
                    logger.LogWarning(
                        "Marked {Count} outbound message(s) failed: pending longer than {Window} means the provider's answer was lost.",
                        settled,
                        PendingOutcomeWindow);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // A failed pass is reported and the loop continues: the next pass is a minute away
                // and the rows it would settle are not going anywhere.
                logger.LogError(exception, "Outbound reconciliation pass failed; the next pass will retry it.");
            }

            try
            {
                await Task.Delay(CheckInterval, clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
