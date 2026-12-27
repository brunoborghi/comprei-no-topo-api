using System.Text.Json;
using Google.Cloud.Firestore.V1;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed partial class PortfolioReadWorkload
{
    // Only the emulator creates traces. No credential or live endpoint enters
    // the test process. Index probes are independent of the measured workload.
    [Trait("Category", "Integration"), Trait("Suite", "IndexAudit")]
    [IntegrationFact("E06_DISTRIBUTION", null)]
    public async Task IndexShapesMatchAllMeasuredActions()
    {
        var sample = Distribution.Load(Environment.GetEnvironmentVariable("E06_DISTRIBUTION")!);
        foreach (var profile in new Distribution?[] { null, sample })
        {
            foreach (var variant in new[] { "reference", "commands", "optimized" })
            {
                var packed = variant == "optimized";
                var combined = variant != "reference";
                var label = (profile == null ? "frozen-" : "distribution-") + variant;
                var audit = new IndexAudit();
                await MeasurePortfolio(combined, combined, combined, combined, packed, profile, packed, audit);
                Assert.Equal(86, audit.Actions.Count);
                Assert.Equal(36, audit.Actions.Sum(s => s.Writes));
                Assert.Equal(8, audit.Commits.Count(c => c.Action >= 0));
                Assert.Equal(4, audit.Actions.Count(s => s.Action == "delete"));
                Assert.Equal(audit.Actions.Sum(s => s.Pages), audit.Queries.Count);
                Assert.All(audit.Queries, q => Assert.InRange(q.Action, 0, 85));
                Assert.Equal(audit.Actions.Sum(s => s.Reads), audit.PointHits + audit.Queries.Sum(q => q.Returned));
                Assert.Equal(audit.Actions.Sum(s => s.Misses), audit.PointMisses);
                var target = Path.GetDirectoryName(Environment.GetEnvironmentVariable("E01_REPORT")!)!;
                await File.WriteAllTextAsync(Path.Combine(target, label + ".json"),
                    JsonSerializer.Serialize(audit));
            }
        }
    }

    private sealed record IndexQuery(int Action, string Parent, JsonElement Query)
    {
        public int Returned { get; set; }
    }

    private sealed record SyntheticCommit(int Action, JsonElement[] Writes);

    private sealed class IndexAudit
    {
        public string Root { get; set; } = "";
        public int Current { get; set; } = -1;
        public int PointHits { get; private set; }
        public int PointMisses { get; private set; }
        public List<Sample> Actions { get; } = [];
        public List<SyntheticCommit> Commits { get; } = [];
        public List<IndexQuery> Queries { get; } = [];

        private static JsonElement Wire(Google.Protobuf.IMessage value) =>
            JsonSerializer.Deserialize<JsonElement>(Google.Protobuf.JsonFormatter.Default.Format(value));

        public IndexQuery? Start(object request)
        {
            if (Current < 0 || request is not RunQueryRequest run) return null;
            Assert.True(run.Parent == Root || run.Parent == Root + "/users/synthetic");
            var query = new IndexQuery(Current, run.Parent, Wire(run.StructuredQuery));
            Queries.Add(query);
            return query;
        }

        public void Count(IndexQuery? query, object response)
        {
            if (Current < 0) return;
            if (response is RunQueryResponse { Document: not null }) query!.Returned++;
            if (response is BatchGetDocumentsResponse point)
            {
                if (point.Found != null) PointHits++;
                if (point.Missing.Length > 0) PointMisses++;
            }
        }

        public void Commit(CommitRequest commit)
        {
            if (commit.Writes.Count == 0) return;
            Assert.All(commit.Writes, w => Assert.StartsWith(Root + "/users/synthetic/",
                w.Update?.Name ?? w.Delete));
            Commits.Add(new(Current, commit.Writes.Select(Wire).ToArray()));
        }
    }
}
