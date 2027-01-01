using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Application.UseCases.Insights;

/// The sentence of the investor about why an asset is held. Nothing here asks the model.
public sealed class ManageTheses(IInsightStore store, TimeProvider clock)
{
    public const int MaxText = 240, Kept = 60;

    public async Task<ThesesResponse> ListAsync(string uid, CancellationToken ct) => new(await store.ReadThesesAsync(uid, ct));

    public async Task<ThesisSaved> SaveAsync(string uid, string ticker, SaveThesisRequest body, CancellationToken ct)
    {
        if (Key(ticker) is not { } key) return new(ThesisOutcome.InvalidTicker);
        // Kept as it was written. The text is refused, never corrected.
        if (body.Text is not { Length: <= MaxText } text || string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))
            return new(ThesisOutcome.InvalidText);
        return await store.SaveThesisAsync(uid, key, text, body.BaseVersion, clock.GetUtcNow(), ct);
    }

    /// A ticker that cannot have a thesis has nothing to delete.
    public Task DeleteAsync(string uid, string ticker, CancellationToken ct) =>
        Key(ticker) is { } key ? store.DeleteThesisAsync(uid, key, ct) : Task.CompletedTask;

    /// The ticker names the document, and the database keeps "." and "__" for itself.
    internal static string? Key(string? ticker)
    {
        var key = (ticker ?? "").Trim().ToUpperInvariant();
        return MarketSymbols.IsSafeSymbol(key) && key.Any(char.IsAsciiLetterOrDigit) && !key.StartsWith("__", StringComparison.Ordinal) ? key : null;
    }
}
