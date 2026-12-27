using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Api.Gax;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.LedgerLayout;

public static class LedgerTool
{
    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            var report = await RunAsync(args, Environment.GetEnvironmentVariable("CNT_LAYOUT_UID"), stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(report));
            return 0;
        }
        catch (ArgumentException)
        {
            Console.Error.WriteLine("Informe CNT_LAYOUT_UID e os argumentos <project> <database> <revision> blocks|individual --plan|--apply.");
            return 2;
        }
        catch (Exception e)
        {
            // Avoid exposing document paths, IDs, individual amounts or ADC diagnostics.
            Console.Error.WriteLine($"Conversão não confirmada ({e.GetType().Name}). Confira o plano antes de retomar.");
            return 1;
        }
    }

    public static Task<LedgerConversion> RunAsync(string[] args, string? uid, CancellationToken ct)
    {
        if (args is not [var project, var database, var value, "blocks" or "individual", "--plan" or "--apply"] ||
            string.IsNullOrWhiteSpace(uid) || uid.Contains('/') || uid.Trim() != uid ||
            string.IsNullOrWhiteSpace(project) || project.Contains('/') ||
            string.IsNullOrWhiteSpace(database) || database.Contains('/') ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision <= 0)
            throw new ArgumentException();

        var emulator = Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST");
        var local = project.StartsWith("demo-", StringComparison.Ordinal);
        if (local != !string.IsNullOrEmpty(emulator) ||
            local && (!Uri.TryCreate("http://" + emulator, UriKind.Absolute, out var address) || !address.IsLoopback))
            throw new ArgumentException();
        var db = new FirestoreDbBuilder
        {
            ProjectId = project,
            DatabaseId = database,
            EmulatorDetection = local ? EmulatorDetection.EmulatorOnly : EmulatorDetection.ProductionOnly
        }.Build();
        return new FirestorePortfolioRepository(db).ConvertLedgerAsync(
            uid, revision, args[3] == "blocks", args[4] == "--apply", ct);
    }
}
