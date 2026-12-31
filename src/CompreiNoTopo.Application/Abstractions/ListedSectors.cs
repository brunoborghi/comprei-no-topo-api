namespace CompreiNoTopo.Application.Abstractions;

public interface IListedSectorReader
{
    /// The sector the exchange gives to the symbol, or the one of the source with the name the exchange uses.
    /// Null when neither is known. Reads only what is stored: never asks the provider and never throws for the store.
    Task<string?> ReadSectorAsync(string? symbol, string? sourceSector, CancellationToken ct);
}
