using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed class NamedPortfolioAlerts : IPortfolioAlerts
{
    private readonly Lazy<FirestoreDb> _db;

    public NamedPortfolioAlerts() => _db = new(() => new FirestoreDbBuilder
    {
        ProjectId = "manifest-camera-vlhpf",
        DatabaseId = "ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8"
    }.Build());

    internal NamedPortfolioAlerts(FirestoreDb emulator) => _db = new(() => emulator);

    public async Task<List<PriceAlert>> ReadAsync(string uid, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(uid) || uid.Contains('/'))
            throw new PortfolioConflictException("Titular inválido.");
        try
        {
            var alerts = _db.Value.Collection("users").Document(uid).Collection("priceAlerts");
            var snapshot = await alerts.Limit(101).GetSnapshotAsync(ct);
            if (snapshot.Count > 100) throw new PortfolioConflictException("Cobertura de alertas incompleta.");
            return snapshot.Documents.Select(doc =>
            {
                if (!doc.TryGetValue<string>("ownerId", out var owner) || owner != uid ||
                    FirestorePortfolioRepository.MapPriceAlert(doc, uid) is not { } alert)
                    throw new PortfolioConflictException("Alerta inválido ou de outro titular.");
                return alert;
            }).ToList();
        }
        catch (Exception ex) when (ex is RpcException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            throw new FirestoreUnavailableException("Alertas temporariamente indisponíveis.");
        }
    }
}
