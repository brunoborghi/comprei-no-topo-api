using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;

namespace CompreiNoTopo.Infrastructure.Market;

/// Whether a source that can confirm the income of a ticker answered about it. For B3 that is brapi or B3 itself,
/// and for an asset abroad the feed. It asks for nothing: it reads the state the collections store.
internal static class IncomeSources
{
    /// The source with what the official collection found about a ticker brapi says nothing of.
    public const string Coverage = "brapiCoverage";
    public const string NotCovered = "not_covered", Empty = "empty", Unavailable = "source_unavailable";

    public static string? Gap(string ticker, IReadOnlyCollection<ServerCorporateEvent> events, IReadOnlyDictionary<string, SourceCollection>? sources,
        bool chosen, bool brapi = false, bool b3 = false, bool feed = false)
    {
        // A history settled by the administrator is confirmed.
        if (chosen) return null;
        var cash = events.Where(e => e.Kind.ToLowerInvariant() is "dividend" or "jcp").ToList();
        bool Said(string source, bool now) => now || sources?.GetValueOrDefault(source)?.AnsweredAt is not null ||
            cash.Any(e => e.Source.Equals(source, StringComparison.OrdinalIgnoreCase));
        if (!MarketProxyService.IsB3Symbol(BrapiSymbols.Canonical(ticker))) return Said("yahoo", feed) ? null : Unavailable;
        if (Said("brapi", brapi) || Said("b3", b3))
            // An empty list does not confirm the income only the feed has: for a fund the provider does not know, it answers one.
            return cash.Count > 0 && cash.All(e => e.Source.Equals("yahoo", StringComparison.OrdinalIgnoreCase)) ? NotCovered : null;
        return sources?.GetValueOrDefault(Coverage)?.Answer switch
        {
            // Left out of an answer that came, and without any income in the feed: it pays nothing.
            Empty when cash.Count == 0 && Said("yahoo", feed) => null,
            NotCovered => NotCovered,
            _ => Unavailable
        };
    }
}
