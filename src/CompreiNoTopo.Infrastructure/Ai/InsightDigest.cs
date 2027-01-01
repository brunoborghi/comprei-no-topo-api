using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Insights;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Infrastructure.Ai;

/// <summary>
/// O que o app envia para a carta e para as explicações. Só nomes de listas fechadas, códigos conferidos e números na faixa
/// passam. O resto é descartado em silêncio. Os nomes de saída são os que o modelo lê.
/// </summary>
internal static partial class InsightDigest
{
    private const int MaxFindings = 8, MaxFacts = 24, MaxTickers = 6, MaxText = 40;

    private sealed record Kind(string Description, params string[] Metrics);

    // Nomes de InsightKind e InsightMetric no app. O primeiro número é o que dá sentido ao achado.
    private static readonly FrozenDictionary<string, Kind> Kinds = new Dictionary<string, Kind>
    {
        ["asset_weight"] = new("peso de um ativo na carteira", "pct", "limit"),
        ["top_three"] = new("soma dos três maiores ativos na carteira", "pct", "limit"),
        ["sector_weight"] = new("peso de um setor na carteira", "pct", "limit"),
        ["class_drift"] = new("distância entre o peso de uma classe e a meta do investidor", "gapPp", "pct", "targetPct"),
        ["income_cut"] = new("queda dos proventos do ativo em 12 meses, contra os 12 anteriores", "pct"),
        ["income_raise"] = new("alta dos proventos do ativo em 12 meses, contra os 12 anteriores", "pct"),
        ["income_dependency"] = new("parte de um só ativo nos proventos de 12 meses", "pct", "limit"),
        ["twin_assets"] = new("dois ativos que se movem quase juntos", "correlation", "limit", "months"),
        ["below_peak"] = new("distância da carteira até o maior patrimônio", "pct"),
        ["behind_cdi"] = new("retorno da carteira contra o CDI em 12 meses", "gapPp"),
        ["ex_date_soon"] = new("data-com de um provento nos próximos dias", "days"),
        ["thesis_changed"] = new("a tese do investidor sobre o ativo ficou em dúvida ou foi quebrada na última conferência"),
        ["vacancy_up"] = new("vacância do fundo imobiliário, contra seis meses antes", "pct", "gapPp")
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> MetricNames = new Dictionary<string, string>
    {
        ["pct"] = "percentual",
        ["limit"] = "limiteAcompanhado",
        ["targetPct"] = "metaPct",
        ["gapPp"] = "diferencaEmPontosPercentuais",
        ["correlation"] = "correlacao",
        ["months"] = "meses",
        ["days"] = "dias"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Nulo quando não sobra achado nem resumo da Travessia.</summary>
    public static LetterFacts? Read(JsonElement? findings, JsonElement? journey, DateTimeOffset now)
    {
        var (ids, items) = (new List<string>(), new JsonArray());
        if (findings is { ValueKind: JsonValueKind.Array } list)
            foreach (var source in list.EnumerateArray().Take(MaxFindings))
                if (ReadFinding(source) is { } item && !ids.Contains(item.Id))
                {
                    ids.Add(item.Id);
                    items.Add((JsonNode)item.Data);
                }
        var note = JourneyNote.Read(journey, PinTickers(journey), now);
        return ids.Count == 0 && note is null ? null : new(ids, items, note is null ? null : JsonNode.Parse(note.Data)!.AsObject());
    }

    // O pedido da carta não traz a carteira. O ativo do marco passa pela mesma conferência do assunto de um achado.
    private static IEnumerable<string> PinTickers(JsonElement? journey) =>
        journey is { ValueKind: JsonValueKind.Object } source && source.TryGetProperty("pins", out var pins) && pins.ValueKind == JsonValueKind.Array
            ? pins.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).Select(p => JourneyNote.Text(p, "ticker")?.Trim())
                .Where(MarketSymbols.IsSafeSymbol).Select(t => t!)
            : [];

    private static (string Id, JsonObject Data)? ReadFinding(JsonElement source)
    {
        // O identificador também vai ao modelo, então cada parte dele é conferida.
        if (source.ValueKind != JsonValueKind.Object || JourneyNote.Text(source, "kind") is not { } name || !Kinds.TryGetValue(name, out var kind) ||
            JourneyNote.Text(source, "id") is not { } id || !FindingKinds.IsId(id) || id.Split(':') is not [var prefix, var about, var period] ||
            prefix != name || !IsSubject(about) || !PeriodRegex().IsMatch(period))
            return null;
        var data = new JsonObject { ["id"] = id, ["achado"] = kind.Description };
        // Vazio quando o achado é da carteira inteira.
        if (JourneyNote.Text(source, "subject") is { Length: > 0 } subject)
        {
            if (!IsSubject(subject)) return null;
            data["assunto"] = subject;
        }
        if (name == "twin_assets" && JourneyNote.Text(source, "otherSubject") is { } other && MarketSymbols.IsSafeSymbol(other)) data["outroAtivo"] = other;
        var metrics = source.TryGetProperty("metrics", out var found) && found.ValueKind == JsonValueKind.Object ? found : default;
        foreach (var metric in kind.Metrics)
            if (Number(metrics, metric, -100, 1000) is { } value) data[MetricNames[metric]] = value;
        return kind.Metrics.Length > 0 && !data.ContainsKey(MetricNames[kind.Metrics[0]]) ? null : (id, data);
    }

    private static bool IsSubject(string text) => MarketSymbols.IsSafeSymbol(text) ||
        text.Length <= MaxText && !string.IsNullOrWhiteSpace(text) && text.All(c => char.IsLetter(c) || c is ' ' or '/' or '-');

    private static double? Number(JsonElement source, string name, double min, double max) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) && number >= min && number <= max ? number : null;

    [GeneratedRegex(@"\A\d{4}(?:T[1-4]|-\d{2}(?:-\d{2})?)\z")]
    private static partial Regex PeriodRegex();

    // Explicações

    /// <summary>
    /// Itens com nome e números. O nome vem de uma lista de códigos em <paramref name="List"/> ou, sem ela, de uma classe por item:
    /// class1, class2. Os números seguem a posição: asset1Pct, class2TargetPct.
    /// </summary>
    private sealed record Series(string Output, string Item, string? List, int Max, params (string Suffix, string Name)[] Numbers);

    private sealed record Question(string Text, (string Key, string Name)[] Numbers, params Series[] Series);

    private static readonly (string, string)[] Share = [("Pct", "percentual")];

    private static readonly FrozenDictionary<string, Question> Questions = new Dictionary<string, Question>
    {
        ["income_sources"] = new("De onde vem a renda de proventos dos últimos 12 meses?", [("topThreePct", "tresMaioresPagadoresPct")],
            new("porClasse", "class", null, 8, Share), new("maioresPagadores", "asset", "topAssets", 5, Share)),
        ["concentration"] = new("Onde a carteira está concentrada?", [("topThreePct", "tresMaioresAtivosPct"), ("sectorPct", "maiorSetorPct")],
            new("porClasse", "class", null, 8, Share), new("maioresAtivos", "asset", "topAssets", 5, Share)),
        ["goal_gap"] = new("Quanto falta para as metas por classe?", [],
            new Series("classes", "class", null, 10, ("Pct", "pesoPct"), ("TargetPct", "metaPct"), ("GapPp", "diferencaEmPontosPercentuais"))),
        ["month_movers"] = new("O que mais subiu e mais caiu no último mês fechado?", [],
            new("altas", "riser", "risers", 3, Share), new("quedas", "faller", "fallers", 3, Share)),
        ["versus_indexes"] = new("Como a carteira foi contra CDI, IPCA e IBOV?",
            [("portfolioPct", "carteiraPct"), ("cdiPct", "cdiPct"), ("ipcaPct", "ipcaPct"), ("ibovPct", "ibovPct"), ("months", "meses")]),
        ["market_drop"] = new("O que acontece com a carteira em uma queda da bolsa?",
            [("shockPct", "quedaDaBolsaPct"), ("portfolioPct", "efeitoNaCarteiraPct"), ("equityPct", "parteEmRendaVariavelPct")])
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static string QuestionText(string question) => Questions[question].Text;

    /// <summary>Nulo quando a pergunta é desconhecida ou não sobra número.</summary>
    public static JsonObject? ReadFacts(string question, JsonElement? facts)
    {
        if (facts is not { ValueKind: JsonValueKind.Object } source || !Questions.TryGetValue(question, out var known)) return null;
        var sent = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var entry in source.EnumerateObject().Take(MaxFacts)) sent[entry.Name] = entry.Value;
        double? Value(string key) => sent.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var number) && double.IsFinite(number) && Math.Abs(number) <= 1000 ? number : null;

        var data = new JsonObject();
        foreach (var series in known.Series)
        {
            var names = series.List is { } list ? Tickers(sent.GetValueOrDefault(list)) : [.. Enumerable.Range(1, series.Max).Select(i => Class(sent.GetValueOrDefault(series.Item + i)))];
            var items = new JsonArray();
            for (var i = 0; i < Math.Min(names.Length, series.Max); i++)
            {
                if (names[i] is not { } name) continue;
                var item = new JsonObject { [series.List is null ? "classe" : "ativo"] = name };
                foreach (var (suffix, label) in series.Numbers)
                    if (Value($"{series.Item}{i + 1}{suffix}") is { } number) item[label] = number;
                // Sem número não há o que explicar sobre ele.
                if (item.Count > 1) items.Add((JsonNode)item);
            }
            if (items.Count > 0) data[series.Output] = items;
        }
        foreach (var (key, label) in known.Numbers)
            if (Value(key) is { } number) data[label] = number;
        return data.Count == 0 ? null : data;
    }

    // O código inválido fica nulo, para o número seguinte não trocar de dono.
    private static string?[] Tickers(JsonElement value) => value.ValueKind != JsonValueKind.Array ? [] :
        [.. value.EnumerateArray().Take(MaxTickers).Select(t => JourneyNote.Decode(t) is { } code && MarketSymbols.IsSafeSymbol(code) ? code.Trim().ToUpperInvariant() : null)];

    private static string? Class(JsonElement value) =>
        JourneyNote.Decode(value) is { } name ? PortfolioConstants.ValidAssetClasses.FirstOrDefault(c => c == name) : null;
}
