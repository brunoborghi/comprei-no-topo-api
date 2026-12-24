using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Api.Extensions;

internal sealed class PortfolioMaintenanceWorker(IPortfolioRepository repository, IConfiguration config,
    ILogger<PortfolioMaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (repository is not FirestorePortfolioRepository { IsConfigured: true } store) return;
        do
        {
            try
            {
                var mode = config["Portfolio:Maintenance"];
                if (mode is "diagnose" or "recover" or "purge")
                    await store.RunMaintenanceAsync(mode != "diagnose", mode == "purge",
                        message => logger.LogInformation("Portfolio maintenance {Result}", message), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Portfolio maintenance failed {Kind}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        } while (!stoppingToken.IsCancellationRequested);
    }
}
