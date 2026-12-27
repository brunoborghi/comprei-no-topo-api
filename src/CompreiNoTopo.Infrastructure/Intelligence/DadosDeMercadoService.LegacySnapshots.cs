using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.Abstractions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService
{
    private void HydrateFromDisk(string directory)
    {
        try
        {
            var manifestPath = Path.Combine(directory, "manifest.json");
            if (File.Exists(manifestPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, DumpDatasetMeta>>(File.ReadAllText(manifestPath), JsonOpts);
                if (loaded is not null)
                {
                    foreach (var kv in loaded)
                    {
                        if (_datasets.ContainsKey(kv.Key)) _datasets[kv.Key] = kv.Value;
                    }
                }
            }
            var finPath = Path.Combine(directory, "financials.json");
            if (File.Exists(finPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, CvmFinancialsPayload>>(File.ReadAllText(finPath), JsonOpts);
                if (loaded is not null)
                    foreach (var kv in loaded) _dumpFinancials[kv.Key] = kv.Value;
            }
            var evPath = Path.Combine(directory, "events.json");
            if (File.Exists(evPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<ServerCorporateEvent>>>(File.ReadAllText(evPath), JsonOpts);
                if (loaded is not null)
                    foreach (var kv in loaded) _dumpEvents[kv.Key] = kv.Value;
            }
            var macroPath = Path.Combine(directory, "macro.json");
            if (File.Exists(macroPath))
                _dumpMacro = JsonSerializer.Deserialize<MacroSnapshotPayload>(File.ReadAllText(macroPath), JsonOpts);

            var flowPath = Path.Combine(directory, "investor-flow.json");
            _flowCollectedAt = _datasets["investor-flow-5y"].IngestedAt ?? "";
            if (File.Exists(flowPath))
                _dumpFlowSeries = JsonSerializer.Deserialize<List<InvestorFlowPoint>>(File.ReadAllText(flowPath), JsonOpts) ?? [];
        }
        catch
        {
            // Ignore cold-start read issues
        }
    }
}
