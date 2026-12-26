using System.Security.Cryptography;
using System.Text;

namespace CompreiNoTopo.Application.Abstractions;

public sealed class JobUnavailableException() : Exception("Reserva indisponível, vencida ou invalidada.");

public sealed record JobLease(string Slot, string Run, string Role, long Generation, string Token,
    int Attempt, DateTimeOffset Until, IReadOnlySet<string> Cursor, string? Receipt = null)
{
    public bool Rehearsal => Role == "rehearsal";
    public JobPublication Step(string name) => new(this, Digest(name));
    public static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed record JobPublication(JobLease Lease, string Id)
{
    public bool Completed => Lease.Cursor.Contains(Id);
}

// Collection may read an existing snapshot, but its only persistent output
// must be the indicator committed under its own reservation.
public interface ITreasuryIndicatorReader
{
    Task<IReadOnlyDictionary<string, double>> ReadRedemptionPricesAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<DateOnly, double>> GetHistoricalDailyCdiPctAsync(CancellationToken ct);
}
