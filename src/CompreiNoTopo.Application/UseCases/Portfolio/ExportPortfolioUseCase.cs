using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class ExportPortfolioUseCase(IPortfolioReader repository, IPortfolioAlerts? alerts = null,
    PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task<PortfolioExportResult> ExecuteAsync(string uid, string? format, CancellationToken ct)
    {
        var snapshot = (await repository.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(_releases);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var cleanFormat = string.Equals(format?.Trim(), "csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "json";

        if (cleanFormat == "csv")
        {
            var sb = new StringBuilder();
            sb.AppendLine("date,group,type,ticker,assetClass,quantity,unitPrice,totalBrl,feesBrl,status,notes");
            foreach (var tx in snapshot.Transactions.OrderBy(t => t.Date, StringComparer.Ordinal))
            {
                sb.Append(EscapeCsv(tx.Date)).Append(',')
                  .Append(EscapeCsv(tx.Group)).Append(',')
                  .Append(EscapeCsv(tx.Type)).Append(',')
                  .Append(EscapeCsv(tx.Ticker ?? string.Empty)).Append(',')
                  .Append(EscapeCsv(tx.AssetClass)).Append(',')
                  .Append(tx.Quantity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(tx.UnitPrice?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(tx.TotalBrl.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                  .Append(tx.FeesBrl.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
                  .Append(EscapeCsv(tx.Status)).Append(',')
                  .AppendLine(EscapeCsv(tx.Notes));
            }

            return new PortfolioExportResult(
                Format: "csv",
                ContentType: "text/csv; charset=utf-8",
                FileName: $"comprei-no-topo-transactions-{stamp}.csv",
                Content: sb.ToString());
        }

        if (alerts is not null)
            snapshot = (snapshot with { PriceAlerts = await alerts.ReadAsync(uid, ct) }).RequireComplete(uid);
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        // Quotes stay out of every reading of the book. The owner's own file is the one place they are written.
        if (snapshot.PlanQuotes.Count > 0)
        {
            var document = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
            document["planQuotes"] = JsonSerializer.SerializeToNode(snapshot.PlanQuotes
                .OrderBy(q => q.Ticker, StringComparer.Ordinal).ThenBy(q => q.Day)
                .Select(q => new { q.Ticker, Day = q.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), q.Quote }), JsonOptions);
            json = document.ToJsonString(JsonOptions);
        }
        return new PortfolioExportResult(
            Format: "json",
            ContentType: "application/json; charset=utf-8",
            FileName: $"comprei-no-topo-backup-{stamp}.json",
            Content: json);
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}
