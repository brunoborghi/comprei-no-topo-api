using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class PortfolioMaintenanceWorker(IPortfolioMaintenance repository, IConfiguration config,
    JobReservations jobs, ILogger<PortfolioMaintenanceWorker> logger, IProductEvents? events = null)
{
    public async Task Sweep(CancellationToken ct)
    {
        var mode = config["Portfolio:Maintenance"];
        if (mode is not ("diagnose" or "recover" or "purge")) return;
        var period = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 21600;
        var round = new JobRound(ServerJob.PortfolioMaintenance, jobs, events);
        try { await round.RunAsync(() => RunAsync(mode, period, ct)); }
        finally { await round.TellAsync(); }
    }

    private Task<bool> RunAsync(string mode, long period, CancellationToken ct) =>
        jobs.RunAsync("maintenance", $"{mode}/{period}", TimeSpan.FromSeconds(90), async (lease, token) =>
        {
            await repository.RunReservedMaintenanceAsync(lease, mode != "diagnose", mode == "purge",
                message => logger.LogInformation("Portfolio maintenance {Result}", message), token);
            return true;
        }, ok => ok, ct);
}
