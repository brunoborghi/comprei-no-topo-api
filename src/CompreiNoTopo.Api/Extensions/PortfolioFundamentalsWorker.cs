using System.Collections.Concurrent;
using System.Threading.Channels;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CompreiNoTopo.Tests")]

namespace CompreiNoTopo.Api.Extensions;

internal sealed class PortfolioFundamentalsWorker(FirestoreDbFactory factory, MarketEnrichment market,
    IConfiguration config, ILogger<PortfolioFundamentalsWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, byte> owners = new(StringComparer.Ordinal);
    private readonly Channel<string> registrations = Channel.CreateUnbounded<string>();

    public void Register(string uid)
    {
        if (config.GetValue("Fundamentals:Enabled", true) && !string.IsNullOrWhiteSpace(uid) &&
            !uid.Contains('/') && owners.TryAdd(uid, 0))
            registrations.Writer.TryWrite(uid);
    }

    private string[] ConfiguredOwners() => (config["Market:OfficialOwners"] ?? "").Split(',',
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public async Task<(int Total, int Missing)?> Sweep(CancellationToken ct)
    {
        var ids = ConfiguredOwners();
        if (!config.GetValue("Fundamentals:Enabled", true) || !factory.IsConfigured ||
            ids.Length == 0 || ids.Any(id => id.Contains('/'))) return null;
        var positions = new HashSet<(string Ticker, string Category)>();
        foreach (var uid in ids.Distinct())
        {
            var user = factory.GetRequiredDb().Collection("users").Document(uid);
            var snapshot = await user.Collection("assets").Select("ownerId", "quantity", "ticker", "assetClass")
                .GetSnapshotAsync(ct);
            foreach (var doc in snapshot.Documents)
                if (Position(uid, doc.ToDictionary()) is { } symbol) positions.Add(symbol);
        }
        var missing = 0;
        foreach (var symbol in positions)
        {
            var result = await market.Find(symbol.Ticker, symbol.Category, ct);
            if (result == null || result.CollectedAt.AddDays(1) <= DateTimeOffset.UtcNow) missing++;
        }
        return (positions.Count, missing);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Fundamentals:Enabled", true) || !factory.IsConfigured) return;
        foreach (var uid in ConfiguredOwners())
            Register(uid);

        var watchers = new List<Task>();
        try
        {
            await foreach (var uid in registrations.Reader.ReadAllAsync(stoppingToken))
                watchers.Add(Watch(uid, stoppingToken));
        }
        finally { await Task.WhenAll(watchers); }
    }

    internal static (string Ticker, string Category)? Position(string uid, IReadOnlyDictionary<string, object> data)
    {
        if (data.GetValueOrDefault("ownerId") as string != uid ||
            data.GetValueOrDefault("assetClass") is not string category || category is not ("Ações BR" or "FIIs") ||
            data.GetValueOrDefault("quantity") is not (double and > 0 or long and > 0) ||
            data.GetValueOrDefault("ticker") is not string raw) return null;
        var ticker = raw.Trim().ToUpperInvariant();
        if (ticker.EndsWith(".SA", StringComparison.Ordinal)) ticker = ticker[..^3];
        if (!System.Text.RegularExpressions.Regex.IsMatch(ticker, @"^[A-Z0-9]{4}[0-9]{1,2}$")) return null;
        return (ticker, category);
    }

    private async Task Watch(string uid, CancellationToken ct)
    {
        var assets = factory.GetRequiredDb().Collection("users").Document(uid).Collection("assets");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Keep only the latest complete snapshot while a batch is running.
                var updates = Channel.CreateBounded<HashSet<(string Ticker, string Category)>>(
                    new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
                var listener = assets.Listen(snapshot =>
                {
                    var positions = new HashSet<(string, string)>();
                    foreach (var doc in snapshot.Documents)
                        if (Position(uid, doc.ToDictionary()) is { } symbol) positions.Add(symbol);
                    updates.Writer.TryWrite(positions);
                }, ct);
                try
                {
                    var current = new HashSet<(string Ticker, string Category)>();
                    var nextSweep = DateTimeOffset.UtcNow;
                    while (!ct.IsCancellationRequested)
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var delay = nextSweep - DateTimeOffset.UtcNow;
                        var sweep = delay <= TimeSpan.Zero;
                        if (!sweep)
                        {
                            wait.CancelAfter(delay);
                            var changed = updates.Reader.WaitToReadAsync(wait.Token).AsTask();
                            if (await Task.WhenAny(listener.ListenerTask, changed) == listener.ListenerTask)
                            {
                                await listener.ListenerTask;
                                break;
                            }
                            sweep = changed.IsCanceled;
                        }
                        if (sweep) nextSweep = DateTimeOffset.UtcNow.AddMinutes(30);
                        var positions = updates.Reader.TryRead(out var latest) ? latest : current;
                        foreach (var symbol in positions)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!sweep && current.Contains(symbol)) continue;
                            try { await market.Find(symbol.Ticker, symbol.Category, ct); }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                logger.LogWarning("Portfolio fundamentals failed for {Ticker}: {Kind}",
                                    symbol.Ticker, ex.GetType().Name);
                            }
                        }
                        current = positions;
                    }
                }
                finally { await listener.StopAsync(CancellationToken.None); }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Portfolio fundamentals listener failed: {Kind}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }
}
