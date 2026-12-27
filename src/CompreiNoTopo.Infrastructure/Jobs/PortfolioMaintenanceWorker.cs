using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class PortfolioMaintenanceWorker(IPortfolioMaintenance repository, IConfiguration config,
    JobReservations jobs, ILogger<PortfolioMaintenanceWorker> logger)
{
    public async Task Sweep(CancellationToken ct)
    {
        var mode = config["Portfolio:Maintenance"];
        if (mode is not ("diagnose" or "recover" or "purge")) return;
        var period = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 21600;
        await jobs.RunAsync("maintenance", $"{mode}/{period}", TimeSpan.FromSeconds(90), async (lease, token) =>
        {
            await repository.RunReservedMaintenanceAsync(lease, mode != "diagnose", mode == "purge",
                message => logger.LogInformation("Portfolio maintenance {Result}", message), token);
            return true;
        }, ok => ok, ct);
    }
}
