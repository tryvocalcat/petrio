using Dapper;
using Microsoft.Extensions.Options;
using Petrio.Data;

namespace Petrio.Services;

/// <summary>Periodically imports replies received by the existing blog inbox.</summary>
internal sealed class BlogRepliesWorker(
    Database database,
    IDiscussionService discussions,
    IOptions<PetrioOptions> options,
    ILogger<BlogRepliesWorker> logger) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RunWorker || !options.Value.AutoSyncReplies)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        var retryAfter = new Dictionary<string, long>();
        do
        {
            ThreadRow? thread = null;
            try
            {
                var now = database.Now;
                foreach (var id in retryAfter.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
                {
                    retryAfter.Remove(id);
                }
                using (var connection = database.Open())
                {
                    thread = connection.QuerySingleOrDefault<ThreadRow>("""
                        SELECT * FROM threads WHERE kind='blog' AND replies_checked < @cutoff AND id NOT IN @retrying
                        ORDER BY replies_checked, published DESC LIMIT 1
                        """, new { cutoff = now - (long)TimeSpan.FromMinutes(15).TotalMilliseconds, retrying = retryAfter.Keys.ToArray() });
                }

                if (thread is not null)
                {
                    await discussions.ImportAsync(thread.Id, stoppingToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (thread is not null)
                {
                    retryAfter[thread.Id] = database.Now + (long)TimeSpan.FromMinutes(15).TotalMilliseconds;
                }
                logger.LogWarning(exception, "Could not synchronize blog replies");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
