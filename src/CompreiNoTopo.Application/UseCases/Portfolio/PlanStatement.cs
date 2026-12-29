namespace CompreiNoTopo.Application.UseCases.Portfolio;

// A word of the statement with its position on the page, in points from the bottom left.
public sealed record StatementWord(int Page, double Left, double Right, double Bottom, string Text);

public interface IStatementReader
{
    IReadOnlyList<StatementWord> Words(Stream pdf);
}

// What any unitized plan statement says, whoever issued it: per month and
// profile, the quote and what each origin moved, earned and holds.
public sealed record StatementOrigin(decimal Movement, decimal Yield, decimal Balance);
public sealed record StatementBlock(DateOnly Month, string Profile, decimal Quote, decimal QuotePct,
    StatementOrigin Participant, StatementOrigin Sponsor, StatementOrigin Total);
public sealed record PlanStatement(string? PlanId, string? PlanCnpj, List<StatementBlock> Blocks, int Unparsed);

// How one issuer's plan is kept in the ledger. Key also prefixes the external
// identifiers, so rows of one issuer never collide with another's.
public sealed record PlanSource(string Key, string AssetClass, IReadOnlyDictionary<string, string> Tickers)
{
    public static readonly PlanSource Unknown = new("", "Previdência / Outros", new Dictionary<string, string>());
    public string? Ticker(string profile) => Tickers.GetValueOrDefault(profile);
}

// One issuer's layout. Everything after the parse is shared.
public interface IStatementSource
{
    PlanSource Plan { get; }
    PlanStatement Parse(IReadOnlyList<StatementWord> words);
}

public sealed class StatementSources(IEnumerable<IStatementSource> sources)
{
    private readonly List<IStatementSource> _sources = [.. sources];

    public bool Knows(string key) => _sources.Any(s => s.Plan.Key == key);
    public bool Wrote(string externalId) => _sources.Any(s => externalId.StartsWith(s.Plan.Key + ":", StringComparison.OrdinalIgnoreCase));
    public PlanSource? Plan(string key) => _sources.FirstOrDefault(s => s.Plan.Key == key)?.Plan;

    // A named source is used as asked. Otherwise the first layout that reads a plan out of the file wins.
    public (PlanSource Plan, PlanStatement Statement) Read(string? key, IReadOnlyList<StatementWord> words)
    {
        foreach (var source in _sources.Where(s => key == null || s.Plan.Key == key))
        {
            var statement = source.Parse(words);
            if (key != null || statement.Blocks.Count > 0 || statement.PlanId != null) return (source.Plan, statement);
        }
        return (PlanSource.Unknown, new(null, null, [], 0));
    }
}
