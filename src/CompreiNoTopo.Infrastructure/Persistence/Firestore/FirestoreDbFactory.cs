using Google.Cloud.Firestore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed class FirestoreDbFactory
{
    public const string DefaultProjectId = "manifest-camera-vlhpf";
    public const string DefaultDatabaseId = "ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8";

    private readonly Lazy<FirestoreDb?> _lazyDb;
    private readonly ILogger<FirestoreDbFactory> _logger;

    public string ProjectId { get; }
    public string DatabaseId { get; }
    public string? InitializationError { get; private set; }

    public FirestoreDbFactory(IConfiguration config, ILogger<FirestoreDbFactory> logger)
    {
        _logger = logger;
        ProjectId = (Environment.GetEnvironmentVariable("FIREBASE_PROJECT_ID")
            ?? config["Firebase:ProjectId"]
            ?? DefaultProjectId).Trim();
        DatabaseId = (Environment.GetEnvironmentVariable("FIRESTORE_DATABASE_ID")
            ?? config["Firebase:FirestoreDatabaseId"]
            ?? DefaultDatabaseId).Trim();

        _lazyDb = new Lazy<FirestoreDb?>(() =>
        {
            try
            {
                var builder = new FirestoreDbBuilder
                {
                    ProjectId = ProjectId,
                    DatabaseId = DatabaseId
                };
                return builder.Build();
            }
            catch (Exception ex)
            {
                InitializationError = ex.Message;
                _logger.LogWarning(
                    ex,
                    "Firestore ADC indisponível (ProjectId={ProjectId}, DatabaseId={DatabaseId}). Operações de persistência retornarão 503 até ADC ser configurado.",
                    ProjectId,
                    DatabaseId);
                return null;
            }
        });
    }

    public bool IsConfigured => _lazyDb.Value is not null;

    public FirestoreDb GetRequiredDb()
    {
        var db = _lazyDb.Value;
        if (db is null)
        {
            throw new FirestoreUnavailableException(
                $"Firestore não inicializado ({InitializationError ?? "ADC ausente"}). Configure Application Default Credentials ou conceda roles/datastore.user no projeto {ProjectId}.");
        }
        return db;
    }
}
