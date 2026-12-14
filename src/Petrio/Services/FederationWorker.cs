using Petrio.Data;
using Petrio.Federation;
using Microsoft.Extensions.Options;

namespace Petrio.Services;

/// <summary>Periodically sends queued federation work and removes expired data.</summary>
/// <param name="services">The service provider.</param>
/// <param name="options">The service settings.</param>
/// <param name="logger">The logger.</param>
internal sealed class FederationWorker(IServiceProvider services, IOptions<PetrioOptions> options, ILogger<FederationWorker> logger)
    : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RunWorker)
        {
            logger.LogWarning("The federation worker is disabled; queued activities will not be delivered");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var nextCatalogRefresh = DateTimeOffset.UtcNow.AddHours(1);
        do
        {
            try
            {
                services.GetRequiredService<Database>().PurgeExpired();
                await services.GetRequiredService<IFederationService>().DrainAsync(stoppingToken);
                if (DateTimeOffset.UtcNow >= nextCatalogRefresh)
                {
                    nextCatalogRefresh = DateTimeOffset.UtcNow.AddHours(1);
                    var count = await services.GetRequiredService<IPostCatalog>().RefreshAsync(stoppingToken);
                    logger.LogInformation("Refreshed {Count} articles from the post manifest", count);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Federation worker iteration failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
