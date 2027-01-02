namespace CompreiNoTopo.Application.Abstractions;

public interface IStreetModeReader
{
    /// <summary>Whether the owner has the street mode on, or null when it could not be read. Each caller says what null means for it.</summary>
    Task<bool?> IsOnAsync(string owner, CancellationToken ct);
}
