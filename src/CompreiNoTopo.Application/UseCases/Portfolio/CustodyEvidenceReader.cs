using System.Text.Json;
using System.Text.Json.Serialization;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// One account per file. No writes to the ledger or FX/tax inference.
public static class CustodyEvidenceReader
{
    private sealed record Statement(string Schema, string Account, CustodyCredit[] Credits);
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    public static IReadOnlyList<CustodyCredit> Read(Stream file, string expectedAccount)
    {
        var statement = JsonSerializer.Deserialize<Statement>(file, Options);
        if (statement is not { Schema: "custody.v1" } || string.IsNullOrWhiteSpace(expectedAccount)
            || statement.Account != expectedAccount || statement.Credits.Length == 0)
            throw new InvalidDataException("Invalid account or custody schema");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var installments = new HashSet<(string Instrument, string Event, string Part)>();
        foreach (var row in statement.Credits)
        {
            if (row is null || new[] { row.EventId, row.Instrument, row.Part, row.CreditId,
                    row.StatementSource, row.Currency }.Any(string.IsNullOrWhiteSpace) ||
                row.CreditDate == default || !ids.Add(row.CreditId) ||
                !installments.Add((row.Instrument, row.EventId, row.Part)))
                throw new InvalidDataException("Missing custody identity or duplicate credit");
        }
        return Array.AsReadOnly(statement.Credits);
    }
}
