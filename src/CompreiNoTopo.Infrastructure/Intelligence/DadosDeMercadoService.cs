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
using CompreiNoTopo.Infrastructure.Market.Brapi;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService : IMarketIntelligence
{
    private static readonly (string Key, string Label, string Description, string Prefix)[] DatasetCatalog =
    [
        ("financial-statements-10y", "Demonstrativos CVM (10 anos)", "DRE, Balanço Patrimonial, DFC e indicadores fundamentalistas oficiais de empresas B3.", "financial-statements-10y"),
        ("dividends-5y", "Dividendos & FIIs B3 (5 anos)", "Proventos, JCP e rendimentos oficiais com data-com e data de pagamento.", "dividends-5y"),
        ("corporate-actions-10y", "Eventos Corporativos (10 anos)", "Desdobramentos (splits), grupamentos e bonificações oficiais da B3.", "corporate-actions-10y"),
        ("macro-indicators-10y", "Indicadores Macro & Focus (10 anos)", "Selic, IPCA, CDI, PTAX e medianas históricas do Boletim Focus BCB.", "macro-indicators-10y"),
        ("yield-curves-10y", "Curvas de Juros ETTJ (10 anos)", "Estrutura a termo das taxas prefixadas (ETTJ Pré) e juro real (ETTJ IPCA+).", "yield-curves-10y"),
        ("investor-flow-5y", "Fluxo de Investidores B3 (5 anos)", "Saldo líquido diário/mensal de Estrangeiros, Institucionais e Pessoa Física na B3.", "investor-flow-5y"),
        ("quotes-5y", "Cotações Históricas B3 (5 anos)", "Fechamentos ajustados e volume histórico de ações, FIIs e BDRs.", "quotes-5y"),
        ("ibov-composition-10y", "Composição Ibovespa (10 anos)", "Pesos históricos teóricos dos papéis na carteira do Ibovespa.", "ibov-composition-10y")
    ];

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly BrapiClient? _brapi;
    private readonly MarketSourcePolicy _sources = new();
    private readonly ISettings? _settings;

    private readonly object _storeLock = new();

    private readonly Dictionary<string, DumpDatasetMeta> _datasets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CvmFinancialsPayload> _dumpFinancials = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ServerCorporateEvent>> _dumpEvents = new(StringComparer.OrdinalIgnoreCase);
    private MacroSnapshotPayload? _dumpMacro;
    private List<InvestorFlowPoint> _dumpFlowSeries = [];
    private string _flowCollectedAt = "";
    private string _manifestUpdatedAt = DateTimeOffset.UtcNow.ToString("O");

    public DadosDeMercadoService(IHttpClientFactory httpClientFactory, IMemoryCache cache,
        FirestoreInvestorFlowStore? flowStore = null, B3InvestorFlow? bdi = null,
        ILogger<DadosDeMercadoService>? logger = null, BrapiClient? brapi = null, ISettings? settings = null,
        MarketSourcePolicy? sources = null)
        : this(null, httpClientFactory, cache)
    {
        _flowStore = flowStore;
        _bdi = bdi;
        _logger = logger;
        _brapi = brapi;
        _settings = settings;
        _sources = sources ?? new();
    }

    internal DadosDeMercadoService(string? dataDir, IHttpClientFactory httpClientFactory, IMemoryCache cache)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;


        foreach (var (key, label, desc, prefix) in DatasetCatalog)
        {
            _datasets[key] = new DumpDatasetMeta(key, label, desc, prefix, false, null, null, 0, 0, 0);
        }

        if (dataDir != null) HydrateFromDisk(Path.GetFullPath(dataDir));
    }

    public int LoadedDumpsCount
    {
        get
        {
            lock (_storeLock)
            {
                return _datasets.Values.Count(d => d.Loaded);
            }
        }
    }

    public DumpStatusSummary GetDumpStatus()
    {
        lock (_storeLock)
        {
            var list = DatasetCatalog.Select(c => _datasets[c.Key]).ToList();
            return new DumpStatusSummary(
                false, // retired provider; field kept for the response contract
                list.Count(d => d.Loaded),
                list.Count,
                list.Sum(d => d.RecordCount),
                _manifestUpdatedAt,
                list);
        }
    }

    public List<ServerCorporateEvent> GetCorporateEventsForTicker(string ticker)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        return _dumpEvents.TryGetValue(clean, out var list) ? [.. list] : [];
    }

    public IReadOnlyCollection<string> GetDumpEventTickers() => [.. _dumpEvents.Keys];
}
