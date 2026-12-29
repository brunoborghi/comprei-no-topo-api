using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Application.Abstractions;

public sealed record OperationReceipt(
    string OperationId, string Action, string Status, string? TransactionId, long? Revision,
    int? AssetCount, DateTimeOffset RecordedAt, [property: JsonIgnore] string Signature)
{
    public DateTimeOffset ExpiresAt => RecordedAt.AddDays(7);
    public bool Expired => DateTimeOffset.UtcNow >= ExpiresAt;
}

public sealed class OperationReplayException(OperationReceipt receipt) : Exception("Tentativa já processada.")
{
    public OperationReceipt Receipt { get; } = receipt;
}

/// <summary>A change the ledger does not take, whatever its revision. Reading the book again does not help.</summary>
public sealed class TransactionRefusedException(string code, string message, string? reason = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? Reason { get; } = reason;
}

public sealed record PortfolioAttempt(string Id, string Action, string Signature, long? ExpectedRevision)
{
    public static bool Valid(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,96}\z");

    public static PortfolioAttempt Create(string id, string action, object payload, long? expected)
    {
        if (!Valid(id) || expected < 0) throw new ArgumentException("Identificador ou revisão inválida.");
        // DTOs are typed before serialization, so JSON whitespace and property order are irrelevant.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, action, expected, payload });
        return new(id, action, Convert.ToHexString(SHA256.HashData(bytes)), expected);
    }

    public void Check(OperationReceipt? existing)
    {
        if (existing == null) return;
        if (existing.Status == "cancelled" || existing.Action != Action || existing.Signature != Signature)
            throw new PortfolioConflictException("Tentativa cancelada ou chave usada para outra operação.");
        throw new OperationReplayException(existing);
    }

    public OperationReceipt Confirm(string transactionId, long revision, int count) =>
        new(Id, Action, "confirmed", transactionId, revision, count, DateTimeOffset.UtcNow, Signature);
}
