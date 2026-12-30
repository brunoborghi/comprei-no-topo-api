using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record TargetResult(bool Updated, long TargetRevision, Dictionary<string, double> ClassTargets, string? Error = null);

public sealed class UpdateClassTargetsUseCase(IClassTargets repository)
{
    public static readonly IReadOnlyList<string> Classes = Array.AsReadOnly(new[] { "Ações BR", "FIIs", "ETFs", "BDRs", PortfolioConstants.ListedFunds, "Stocks EUA", "Cripto", "Tesouro", "Renda Fixa", "Previdência / Outros" });

    public static Dictionary<string, double>? Normalize(Dictionary<string, double>? input)
    {
        if (input == null || input.Count == 0) return null;
        var units = Classes.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        foreach (var (key, value) in input)
        {
            if (!units.ContainsKey(key) || !double.IsFinite(value) || value < 0 || value > 100) return null;
            // Parse the shortest round-trip decimal representation before half-up rounding.
            var amount = decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
            units[key] = (int)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
        }
        var residue = 10000 - units.Values.Sum();
        if (Math.Abs(residue) > 5) return null;
        var largest = Classes.OrderByDescending(k => units[k]).First();
        units[largest] += residue;
        // The newest class only goes to who already sends it.
        return units.Where(p => p.Key != PortfolioConstants.ListedFunds || input.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value / 100d, StringComparer.Ordinal);
    }

    public async Task<TargetResult> ExecuteAsync(string uid, UpdateTargetsRequest req, long expected, CancellationToken ct)
    {
        var targets = Normalize(req.ClassTargets);
        if (targets == null) return new(false, -1, [], "Verifique as classes e os percentuais. Após arredondar, a soma deve ficar entre 99,95% e 100,05%.");
        return await repository.SaveClassTargetsAsync(uid, targets, expected, ct);
    }
}
