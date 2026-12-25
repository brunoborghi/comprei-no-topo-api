using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;
using System.Globalization;
using System.Text.Json;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    static DocumentReference FiscalBook(DocumentReference user, long epoch) =>
        user.Collection("taxInputs").Document(epoch.ToString(CultureInfo.InvariantCulture));

    static TaxInputs DecodeInputs(DocumentSnapshot doc, string uid)
    {
        if (!doc.Exists) return TaxInputs.Empty;
        if (!doc.TryGetValue<string>("ownerId", out var owner) || owner != uid ||
            !doc.TryGetValue<string>("data", out var json) || JsonSerializer.Deserialize<TaxInputs>(json) is not { } inputs)
            throw new PortfolioConflictException("Ajustes fiscais inconsistentes.");
        return inputs;
    }
    public async Task<TaxInputs> ReadTaxInputsAsync(string uid, long epoch, CancellationToken ct) =>
        DecodeInputs(await FiscalBook(UserDoc(database(), uid), epoch).GetSnapshotAsync(ct), uid);

    public Task SaveTaxInputsAsync(string uid, PortfolioCoverage coverage, TaxInputs inputs, CancellationToken ct)
    {
        var db = database();
        var user = UserDoc(db, uid);
        var reference = FiscalBook(user, coverage.ImportEpoch);
        return db.RunTransactionAsync(async tx =>
        {
            var state = await tx.GetSnapshotAsync(user.Collection("consolidated").Document("revision"), ct);
            var current = DecodeInputs(await tx.GetSnapshotAsync(reference, ct), uid);
            if ((state.Exists && state.GetValue<string>("ownerId") != uid) ||
                (state.Exists && state.TryGetValue<long>("revision", out var revision) ? revision : 0) != coverage.Revision ||
                (state.Exists && state.TryGetValue<long>("importEpoch", out var epoch) ? epoch : 0) != coverage.ImportEpoch ||
                current.Version != inputs.Version)
                throw new PortfolioConflictException("A carteira ou os ajustes mudaram. Reabra a conferência.");
            tx.Set(reference, new Dictionary<string,object> {
                ["ownerId"] = uid, ["updatedAt"] = FieldValue.ServerTimestamp,
                ["data"] = JsonSerializer.Serialize(inputs with { Version = checked(inputs.Version + 1) })
            });
        }, cancellationToken: ct);
    }
}
