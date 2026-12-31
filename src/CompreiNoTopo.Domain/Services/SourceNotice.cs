using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

/// The income of a held ticker that two sources tell differently. It informs: no amount changes because of it.
/// Reason is "source_divergence", Count how many events differ and LastExDate the newest of them.
public sealed record SourceNotice(string Ticker, string Reason, int Count, string LastExDate)
{
    public const string Divergence = "source_divergence";

    /// What is held and has its income from the sources of B3. A position that was sold has nothing pending.
    public static string[] Held(PortfolioSnapshot book) =>
        [.. book.Assets.Where(a => a.Quantity > 0 && a.Currency == "BRL" &&
                a.AssetClass is not ("Renda Fixa" or "Tesouro" or "Previdência / Outros" or "Cripto"))
            .Select(a => a.Ticker.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal)];
}
