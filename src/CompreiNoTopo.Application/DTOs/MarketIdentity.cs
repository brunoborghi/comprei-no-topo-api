namespace CompreiNoTopo.Application.DTOs;

public sealed record Instrument(string Id, string IssuerId, string ShareClass, string Venue,
    string Currency, string? Series = null, DateOnly? Maturity = null);
public sealed record InstrumentAlias(Instrument Instrument, string Symbol, DateOnly From, DateOnly? Until = null);
public sealed record PrivateContract(string OwnerId, string IssuerId, string ContractId, DateOnly? Maturity);
public sealed record PositionKey(string OwnerId, string AccountId, string InstrumentId);
public sealed record LotKey(PositionKey Position, string AcquisitionId);
public sealed record Resolution(string Status, Instrument[] Candidates)
{
    public Instrument? Match => Status == "resolved" ? Candidates.Single() : null;
}

public sealed class InstrumentDirectory
{
    readonly InstrumentAlias[] aliases;
    public InstrumentDirectory(IEnumerable<InstrumentAlias> rows)
    {
        aliases = rows.ToArray();
        if (aliases.Any(a => a.Until <= a.From || string.IsNullOrWhiteSpace(a.Symbol) ||
                new[] { a.Instrument.Id, a.Instrument.IssuerId, a.Instrument.ShareClass, a.Instrument.Venue, a.Instrument.Currency }
                    .Any(string.IsNullOrWhiteSpace)) ||
            aliases.GroupBy(x => x.Instrument.Id).Any(g => g.Select(x => x.Instrument).Distinct().Count() > 1))
            throw new ArgumentException("Identidade ou intervalo inválido.");
    }

    static string Clean(string s) => s.Trim().ToUpperInvariant();
    static string Legacy(string s) => new(Clean(s).Where(char.IsLetterOrDigit).ToArray());

    public Resolution Resolve(string symbol, DateOnly day, string? venue = null, bool legacy = false)
    {
        var active = aliases.Where(x => x.From <= day && (x.Until == null || day < x.Until)
            && (string.IsNullOrWhiteSpace(venue) || Clean(x.Instrument.Venue) == Clean(venue)));
        var matches = active.Where(x => Clean(x.Symbol) == Clean(symbol) ||
            (legacy && Legacy(symbol).Length > 0 && Legacy(x.Symbol) == Legacy(symbol))).ToArray();
        var candidates = matches.Select(x => x.Instrument).Distinct().OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var exact = matches.Any(x => Clean(x.Symbol) == Clean(symbol));
        return new(candidates.Length == 0 ? "unknown" : !exact || candidates.Length > 1 ?
            (legacy ? "quarantined" : "ambiguous") : "resolved", candidates);
    }

    public IEnumerable<Resolution> Audit(DateOnly day) => aliases.Select(x => Legacy(x.Symbol))
        .Distinct().Select(key => Resolve(key, day, legacy: true)).Where(r => r.Status == "quarantined");

    // Start of verified registry coverage, not the IPO date.
    public static readonly InstrumentDirectory Catalog = new(new[] {
        new InstrumentAlias(new("cnt:br:001","cnt:issuer:001","ON","B3","BRL"),"PETR3",new(2026,12,22)),
        new InstrumentAlias(new("cnt:br:002","cnt:issuer:001","PN","B3","BRL"),"PETR4",new(2026,12,22))
    });
}

public sealed record MarketReading(double? Value, string Unit, string Nature, DateTimeOffset? AsOf,
    DateTimeOffset? ValidUntil, string Coverage)
{
    /// Why there is no value, when it is known: source_unavailable or not_covered.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    public string State(DateTimeOffset now) => Value == null ? "missing" :
        Nature == "illustrative" ? "illustrative" : ValidUntil <= now ? "stale" :
        Nature == "observed" && AsOf <= now && ValidUntil > now && Coverage == "complete" ? "observed" : "unverified";
}

public sealed record MarketTrace(Resolution Identity, string Source, string Currency, DateTimeOffset CollectedAt,
    string Revision, Dictionary<string, MarketReading> Fields)
{
    public static SearchResultItem Attach(SearchResultItem item, string source, DateTimeOffset collected)
    {
        var venue = item.Exchange;
        var identity = InstrumentDirectory.Catalog.Resolve(item.DisplayTicker, DateOnly.FromDateTime(collected.UtcDateTime), venue);
        if (string.IsNullOrWhiteSpace(venue) || identity.Match is { } found &&
            (found.Currency != item.Currency || item.QuoteType != "EQUITY"))
            identity = new("quarantined", identity.Candidates);
        MarketReading Field(double? value, string unit) => new(value, unit,
            source == "preset" ? "illustrative" : "observed", null, null, value == null ? "missing" : "partial");
        return item with
        {
            Source = source,
            Trace = new(identity, source, item.Currency, collected, "catalog.v1", new()
            {
                ["price"] = Field(item.Price, "currency_per_unit"),
                ["changePct"] = Field(item.ChangePct, "percent"),
                ["volume"] = Field(item.Volume, "provider_volume"),
                ["marketCap"] = Field(item.MarketCap, "currency")
            })
        };
    }

    /// The item with the price a source gave and the time of its trade. Without a quote, without a price and with the reason.
    public static SearchResultItem Quoted(SearchResultItem item, string source, LiveQuoteEntry? quote, string reason, DateTimeOffset collected)
    {
        var priced = Attach(item with { Price = quote?.Price, ChangePct = quote?.ChangePct }, source, collected);
        var fields = priced.Trace!.Fields;
        DateTimeOffset? traded = DateTimeOffset.TryParse(quote?.Clock?.TradedAt, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        fields["price"] = fields["price"] with { AsOf = traded, Reason = quote is null ? reason : null };
        fields["changePct"] = fields["changePct"] with { AsOf = traded };
        return priced;
    }

    public static string Key(SearchResultItem item) => item.Trace?.Identity.Match?.Id ??
        System.Text.Json.JsonSerializer.Serialize(new[] { item.Exchange, item.Currency, item.QuoteType, item.AssetClass, item.Symbol });
}
