using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.Abstractions;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Jobs;

internal sealed class FundamentalsWorker(FirestoreDbFactory factory, IHttpClientFactory clients,
    IConfiguration config, ILogger<FundamentalsWorker> logger)
{
    private sealed record Snapshot(DateTimeOffset CollectedAt, Dictionary<string, FundamentusRow> Rows);
    private sealed class Table(string page)
    {
        public string Page => page;
        public readonly SemaphoreSlim Gate = new(1);
        public volatile Snapshot? Current;
        public DateTimeOffset NextCheck;
    }

    private readonly Table stocks = new("resultado");
    private readonly Table funds = new("fii_resultado");

    public async Task<bool> Collect(JobReservations jobs, CancellationToken ct)
    {
        if (!config.GetValue("Fundamentals:Enabled", true) || !factory.IsConfigured) return false;
        var available = true;
        foreach (var table in new[] { stocks, funds })
        {
            var period = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 21600;
            available &= await jobs.RunAsync("table/" + table.Page, period.ToString(), TimeSpan.FromSeconds(25),
                (lease, token) => Refresh(table, token, lease.Step(table.Page)), ok => ok, ct);
        }
        return available;
    }

    public async Task<(FundamentusRow Data, DateTimeOffset CollectedAt, string AssetClass)?> Find(
        string ticker, string? assetClass, CancellationToken ct)
    {
        foreach (var table in new[] { stocks, funds })
        {
            var category = table == stocks ? "Ações BR" : "FIIs";
            if (assetClass != null && category != assetClass) continue;
            await Refresh(table, ct);
            var snapshot = table.Current;
            if (snapshot != null && snapshot.Rows.TryGetValue(ticker, out var row))
                return (row.Filter(config["DISABLED_FUNDAMENTALS"]), snapshot.CollectedAt, category);
        }
        return null;
    }

    private async Task<bool> Refresh(Table table, CancellationToken ct, JobPublication? publication = null)
    {
        if (!config.GetValue("Fundamentals:Enabled", true) || !factory.IsConfigured) return false;
        await table.Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (publication == null && table.NextCheck > now) return true;
            table.NextCheck = now.AddMinutes(30);
            var doc = factory.GetRequiredDb().Collection("marketFundamentals").Document(table.Page);
            var saved = await doc.GetSnapshotAsync(ct);
            if (saved.Exists && saved.TryGetValue<string>("json", out var json))
                table.Current = JsonSerializer.Deserialize<Snapshot>(json);
            if (table.Current is { } previous && previous.CollectedAt.AddDays(1) > now)
            {
                table.NextCheck = previous.CollectedAt.AddDays(1);
                return true;
            }
            if (publication == null || publication.Completed) return true;

            using var client = clients.CreateClient("Fundamentus");
            var bytes = await client.GetByteArrayAsync($"https://www.fundamentus.com.br/{table.Page}.php", ct);
            var html = Encoding.UTF8.GetString(bytes);
            if (html.Contains('\uFFFD')) html = Encoding.Latin1.GetString(bytes);
            var rows = FundamentusTable.Parse(html, table == funds);
            if (rows.Count < Math.Max(50, (table.Current?.Rows.Count ?? 0) * 0.8))
                throw new InvalidDataException("Incomplete Fundamentus table");
            var next = new Snapshot(now, rows);
            var data = new Dictionary<string, object>
            {
                ["json"] = JsonSerializer.Serialize(next),
                ["source"] = "fundamentus",
                ["collectedAt"] = now.UtcDateTime,
                ["count"] = rows.Count
            };
            await JobDocuments.SaveAsync(saved, data, publication, ct);
            if (!publication.Lease.Rehearsal)
            {
                table.Current = next;
                table.NextCheck = now.AddDays(1);
            }
            logger.LogInformation("Fundamentus {Page} verified {Count} rows", table.Page, rows.Count);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not JobUnavailableException)
        {
            logger.LogWarning(ex, "Fundamentus refresh failed for {Page}", table.Page);
            return false;
        }
        finally { table.Gate.Release(); }
    }
}
