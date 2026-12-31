using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// The alerts, notices and devices, in the database of the app. Not filled yet: it opens no connection until Db is read.
public sealed class NamedAlertStore
{
    private readonly Lazy<FirestoreDb> _db;

    public NamedAlertStore() => _db = new(() => new FirestoreDbBuilder
    {
        ProjectId = "manifest-camera-vlhpf",
        DatabaseId = "ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8"
    }.Build());

    internal NamedAlertStore(FirestoreDb emulator) => _db = new(() => emulator);

    internal FirestoreDb Db => _db.Value;
}
