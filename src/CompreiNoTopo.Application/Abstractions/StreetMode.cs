namespace CompreiNoTopo.Application.Abstractions;

public interface IStreetModeReader
{
    /// <summary>Whether the owner has the street mode on. One that cannot be read counts as on, and never fails the caller.</summary>
    Task<bool> IsOnAsync(string owner, CancellationToken ct);
}
