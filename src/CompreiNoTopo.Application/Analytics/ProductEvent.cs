namespace CompreiNoTopo.Application.Analytics;

/// Only the factories of ProductEvents make one, so neither a name nor a parameter is free. It is not a record: its text
/// would have the account.
public sealed class ProductEvent
{
    internal ProductEvent(string name, string? account, IReadOnlyDictionary<string, object> parameters) =>
        (Name, Account, Parameters) = (name, account, parameters);

    public string Name { get; }
    /// Whose event it is. Null for what belongs to no account.
    public string? Account { get; }
    /// Text or a whole number, by the names of the catalogue.
    public IReadOnlyDictionary<string, object> Parameters { get; }
}
