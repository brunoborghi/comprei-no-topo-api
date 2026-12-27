using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Auth;

public interface IAccountStatus
{
    Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken cancellation);
}

public sealed class FirebaseAccountStatus(HttpClient http, OAuthPkceService oauth) : IAccountStatus
{
    private static readonly Lazy<Task<GoogleCredential>> DefaultCredential =
        new(() => GoogleCredential.GetApplicationDefaultAsync());

    public async Task<bool> IsCurrentAsync(string uid, string email, long authTime, CancellationToken cancellation)
    {
        var credential = (await DefaultCredential.Value.WaitAsync(cancellation))
            .CreateScoped("https://www.googleapis.com/auth/identitytoolkit");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://identitytoolkit.googleapis.com/v1/projects/{oauth.FirebaseProjectId}/accounts:lookup");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ((ITokenAccess)credential).GetAccessTokenForRequestAsync(cancellationToken: cancellation));
        request.Content = JsonContent.Create(new { localId = new[] { uid } });
        using var response = await http.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        using var data = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation),
            cancellationToken: cancellation);
        return IsCurrent(data.RootElement, uid, email, authTime);
    }

    public static bool IsCurrent(JsonElement root, string uid, string email, long authTime)
    {
        if (!root.TryGetProperty("users", out var users) || users.GetArrayLength() != 1) return false;
        var user = users[0];
        return user.GetProperty("localId").GetString() == uid &&
            user.GetProperty("emailVerified").GetBoolean() &&
            string.Equals(user.GetProperty("email").GetString(), email, StringComparison.OrdinalIgnoreCase) &&
            (!user.TryGetProperty("disabled", out var disabled) || !disabled.GetBoolean()) &&
            user.TryGetProperty("validSince", out var bound) &&
            long.TryParse(bound.ToString(), out var validSince) && authTime >= validSince;
    }
}

public interface IJobReceipts
{
    Task<bool> TryBeginAsync(string run, CancellationToken ct);
}

public interface ICodeStore
{
    Task SaveAsync(string code, PendingAuthCode entry, CancellationToken ct);
    Task<PendingAuthCode?> ConsumeAsync(string code, CancellationToken ct);
}

public sealed class FirestoreAccessStore(FirestoreDbFactory factory, TimeProvider clock) : ICodeStore, IJobReceipts
{
    private DocumentReference Reference(string collection, string key) =>
        factory.GetRequiredDb().Collection(collection).Document(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));

    public async Task<bool> TryBeginAsync(string run, CancellationToken ct)
    {
        try
        {
            await Reference("taskRuns", run).CreateAsync(new
            {
                startedAt = FieldValue.ServerTimestamp,
                expiresAt = clock.GetUtcNow().AddDays(7).UtcDateTime
            }, ct);
            return true;
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.AlreadyExists) { return false; }
    }

    public async Task SaveAsync(string code, PendingAuthCode entry, CancellationToken ct) =>
        await Reference("oauthCodes", code).CreateAsync(new
        {
            payload = JsonSerializer.Serialize(entry),
            expiresAt = entry.ExpiresAt.UtcDateTime
        }, ct);

    public Task<PendingAuthCode?> ConsumeAsync(string code, CancellationToken ct)
    {
        var reference = Reference("oauthCodes", code);
        return factory.GetRequiredDb().RunTransactionAsync<PendingAuthCode?>(async transaction =>
        {
            var doc = await transaction.GetSnapshotAsync(reference, ct);
            if (!doc.Exists) return null;
            transaction.Delete(reference);
            return JsonSerializer.Deserialize<PendingAuthCode>(doc.GetValue<string>("payload"));
        }, cancellationToken: ct);
    }
}
