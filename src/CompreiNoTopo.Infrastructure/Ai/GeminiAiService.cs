using CompreiNoTopo.Application.Abstractions;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CompreiNoTopo.Infrastructure.Ai;

public sealed class GeminiApiException(int statusCode, string message)
    : AnalysisUnavailableException(statusCode, message);

public sealed record GeminiJsonResult(
    JsonElement Data,
    string Model,
    bool UsedFallback,
    bool Cached,
    string GeneratedAt);

public sealed partial class GeminiAiService : IInvestorAnalysis
{
    private const long PrimaryCooldownMs = 5 * 60 * 1000;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Func<string?> _key;
    private readonly ILogger<GeminiAiService> _logger;
    private long _primaryCooldownUntilMs;

    public string PrimaryModel { get; }
    public string FallbackModel { get; }

    public GeminiAiService(IHttpClientFactory httpClientFactory, ILogger<GeminiAiService> logger)
        : this(httpClientFactory, GetApiKey, logger) { }

    internal GeminiAiService(IHttpClientFactory httpClientFactory, Func<string?> key, ILogger<GeminiAiService>? logger = null)
    {
        _logger = logger ?? NullLogger<GeminiAiService>.Instance;
        _key = key;
        _httpClientFactory = httpClientFactory;
        PrimaryModel = Environment.GetEnvironmentVariable("GEMINI_PRIMARY_MODEL")?.Trim() is { Length: > 0 } p
            ? p
            : "gemini-4-hydrogen";
        FallbackModel = Environment.GetEnvironmentVariable("GEMINI_FALLBACK_MODEL")?.Trim() is { Length: > 0 } f
            ? f
            : "gemini-3.5-flash-lite";
    }

    public static string? GetApiKey()
    {
        var key = Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim();
        return string.IsNullOrWhiteSpace(key) || key == "MY_GEMINI_API_KEY" ? null : key;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_key());

    public bool IsPrimaryInCooldown =>
        Interlocked.Read(ref _primaryCooldownUntilMs) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public object GetStatus()
    {
        return new
        {
            configured = IsConfigured,
            primaryModel = PrimaryModel,
            fallbackModel = FallbackModel,
            primaryInCooldown = IsPrimaryInCooldown,
            tier = "free",
            cacheEntries = 0
        };
    }

    [GeneratedRegex(@"^```(?:json)?\s*([\s\S]*?)\s*```$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MarkdownJsonFenceRegex();

    [GeneratedRegex(@"503|429|500|502|504|UNAVAILABLE|RESOURCE_EXHAUSTED|high demand|overloaded|timeout|aborted", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TransientErrorRegex();

    // Schema guidance to the provider is not a guarantee about its response.
    private static void ValidateAnalysis(JsonElement content, string[] required)
    {
        static bool HasText(JsonElement item) =>
            item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString());

        static bool IsValid(string key, JsonElement value) => key switch
        {
            "strengths" or "risks" or "macroHighlights" or "watchToday" =>
                value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(HasText),
            "sentiment" => HasText(value) && value.GetString() is "Construtivo" or "Neutro" or "Cauteloso" or "Volátil",
            _ => HasText(value)
        };

        if (content.ValueKind != JsonValueKind.Object ||
            required.Any(key => !content.TryGetProperty(key, out var value) || !IsValid(key, value)))
        {
            throw new GeminiApiException(502, "A IA retornou uma resposta incompleta ou inválida. Tente novamente.");
        }
    }

    public async Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct)
    {
        var ticker = (body.Ticker ?? string.Empty).Trim().ToUpperInvariant();
        var name = (body.Name ?? string.Empty).Trim();
        if (name.Length > 100) name = name[..100];
        var assetClass = (body.AssetClass ?? string.Empty).Trim();
        if (assetClass.Length > 40) assetClass = assetClass[..40];

        if (!MarketProxyService.IsSafeSymbol(ticker) || string.IsNullOrWhiteSpace(name))
        {
            throw new GeminiApiException(400, "Parâmetros do ativo inválidos para análise.");
        }

        var sector = string.IsNullOrWhiteSpace(body.Sector) ? "N/D" : body.Sector.Trim();
        var currency = string.IsNullOrWhiteSpace(body.Currency) ? "BRL" : body.Currency.Trim();
        var priceText = body.Price.HasValue && double.IsFinite(body.Price.Value)
            ? body.Price.Value.ToString("G", CultureInfo.InvariantCulture)
            : "N/D";
        var scoreText = body.Score.HasValue && double.IsFinite(body.Score.Value)
            ? body.Score.Value.ToString("G", CultureInfo.InvariantCulture)
            : "N/D";

        var fundamentalsJson = body.Fundamentals.HasValue ? body.Fundamentals.Value.GetRawText() : "{}";
        var valuationJson = body.Valuation.HasValue ? body.Valuation.Value.GetRawText() : "{}";
        var dreJson = body.DreSummary.HasValue ? body.DreSummary.Value.GetRawText() : "[]";

        var prompt = string.Join('\n',
        [
            $"Analise os indicadores fundamentalistas do ativo {ticker} ({name}, classe {assetClass}, setor {sector}).",
            $"Cotação atual: {currency} {priceText}.",
            $"Score do checklist local: {scoreText}/100.",
            "Não estime indicadores ausentes nem atribua pontuação. Separe dados do emissor por exercício da cotação informada pelo usuário.",
            $"Indicadores fundamentalistas: {fundamentalsJson}.",
            $"Valuation (Graham e Bazin): {valuationJson}.",
            $"Resumo DRE 5 anos: {dreJson}.",
            "Responda em português brasileiro claro, objetivo e técnico, sem recomendação direta de compra ou venda, focando em leitura de múltiplos, qualidade operacional, sustentabilidade de proventos e principais riscos."
        ]);

        var schema = new
        {
            type = "OBJECT",
            properties = new
            {
                summary = new { type = "STRING", description = "Resumo executivo da tese e momento do ativo em 2 a 3 frases." },
                strengths = new { type = "ARRAY", items = new { type = "STRING" }, description = "Lista de 3 pontos fortes objetivos baseados nos indicadores." },
                risks = new { type = "ARRAY", items = new { type = "STRING" }, description = "Lista de 3 riscos ou pontos de atenção objetivos." },
                valuationRead = new { type = "STRING", description = "Leitura direta de preço justo (Graham/Bazin) e múltiplos atuais." },
                dividendRead = new { type = "STRING", description = "Leitura sobre consistência e sustentabilidade de proventos." },
                verdictLabel = new { type = "STRING", description = "Classificação educacional curta (ex: Qualidade com Desconto, Qualidade a Preço Justo, Foco em Renda, Atenção ao Valuation)." }
            },
            required = new[] { "summary", "strengths", "risks", "valuationRead", "dividendRead", "verdictLabel" }
        };

        var result = await RunResilientGeminiJsonAsync(
            prompt,
            "Você é um analista CNPI educacional de uma plataforma financeira brasileira. Produza análises concisas, rigorosas e imparciais baseadas estritamente nos indicadores fornecidos. Nunca invente números que não foram informados; quando um indicador for null/N/D, reconheça a ausência.",
            schema,
            ct);

        ValidateAnalysis(result.Data, schema.required);
        return new
        {
            analysis = result.Data,
            insufficientData = body.DreSummary is not { ValueKind: JsonValueKind.Array } dre || dre.GetArrayLength() == 0,
            generatedAt = result.GeneratedAt,
            model = result.Model,
            usedFallback = result.UsedFallback,
            cached = result.Cached
        };
    }

    public async Task<object> GenerateMarketBriefingAsync(MarketBriefingRequest body, CancellationToken ct)
    {
        var headlines = new List<string>();
        if (body.Headlines.HasValue && body.Headlines.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in body.Headlines.Value.EnumerateArray().Take(12))
            {
                string line = string.Empty;
                if (h.ValueKind == JsonValueKind.String)
                {
                    line = h.GetString() ?? string.Empty;
                }
                else if (h.ValueKind == JsonValueKind.Object)
                {
                    var t = h.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : string.Empty;
                    var p = h.TryGetProperty("publisher", out var pEl) && pEl.ValueKind == JsonValueKind.String ? $" ({pEl.GetString()})" : string.Empty;
                    line = $"{t}{p}".Trim();
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    headlines.Add(line.Length > 180 ? line[..180] : line);
                }
            }
        }

        var portfolioTickers = (body.PortfolioTickers ?? [])
            .Take(20)
            .Select(t => (t ?? string.Empty).Trim())
            .Where(t => t.Length > 0)
            .Select(t => t.Length > 20 ? t[..20] : t)
            .ToList();

        var focusJson = body.Focus.HasValue
            ? body.Focus.Value.GetRawText()
            : body.FocusSummary.HasValue
                ? body.FocusSummary.Value.GetRawText()
                : "[]";
        var indicesJson = body.Indices.HasValue ? body.Indices.Value.GetRawText() : "{}";
        var allocationJson = body.AllocationSummary.HasValue ? body.AllocationSummary.Value.GetRawText() : "{}";

        var prompt = string.Join('\n',
        [
            "Elabore o Resumo Diário Inteligente do Mercado para um investidor brasileiro.",
            $"Manchetes recentes do mercado: {JsonSerializer.Serialize(headlines)}.",
            $"Índices globais atuais: {indicesJson}.",
            $"Expectativas Boletim Focus BCB: {focusJson}.",
            $"Ativos na carteira do investidor: {(portfolioTickers.Count > 0 ? string.Join(", ", portfolioTickers) : "Carteira diversificada")}.",
            $"Alocação aproximada por classe: {allocationJson}.",
            "Responda em português brasileiro claro, analítico, direto e educacional, sem recomendações diretas de compra ou venda. Conecte o cenário macro (juros, inflação, câmbio, bolsa global) com o perfil da carteira informada."
        ]);

        var journey = JourneyNote.Read(body.Journey, portfolioTickers, DateTimeOffset.UtcNow);
        if (journey is not null) prompt += "\n" + JourneyNote.Prompt(journey);

        var schema = new
        {
            type = "OBJECT",
            properties = new Dictionary<string, object>
            {
                ["headline"] = new { type = "STRING", description = "Manchete curta de 1 frase sintetizando o dia de mercado." },
                ["summary"] = new { type = "STRING", description = "Resumo executivo de 2 a 3 frases conectando Brasil, EUA e juros." },
                ["sentiment"] = new
                {
                    type = "STRING",
                    @enum = new[] { "Construtivo", "Neutro", "Cauteloso", "Volátil" },
                    description = "Termômetro de humor do mercado hoje."
                },
                ["macroHighlights"] = new { type = "ARRAY", items = new { type = "STRING" }, description = "3 pontos-chave objetivos sobre macroeconomia, bolsa e juros." },
                ["portfolioImpact"] = new { type = "STRING", description = "Leitura prática de como o cenário de hoje conversa com os ativos e classes da carteira do investidor." },
                ["watchToday"] = new { type = "ARRAY", items = new { type = "STRING" }, description = "3 pontos de atenção ou gatilhos para acompanhar nos próximos pregões." }
            },
            required = new[] { "headline", "summary", "sentiment", "macroHighlights", "portfolioImpact", "watchToday" }
        };
        // Opcional: a falta da nota não invalida o boletim.
        if (journey is not null) schema.properties[JourneyNote.Field] = JourneyNote.Schema(journey);

        var result = await RunResilientGeminiJsonAsync(
            prompt,
            "Você é o estrategista-chefe educacional de uma plataforma brasileira de investimentos. Produza um briefing diário conciso, realista e objetivo baseado exclusivamente nos dados recebidos.",
            schema,
            ct);

        ValidateAnalysis(result.Data, schema.required);
        var briefingDict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in result.Data.EnumerateObject())
        {
            // A nota do modelo só volta depois da conferência abaixo.
            if (prop.Name.Equals(JourneyNote.Field, StringComparison.OrdinalIgnoreCase)) continue;
            briefingDict[prop.Name] = prop.Value.Clone();
        }
        if (journey is not null)
        {
            var (note, outcome) = JourneyNote.Check(result.Data);
            if (note is not null) briefingDict[JourneyNote.Field] = note;
            _logger.LogInformation("Nota da Travessia {Outcome}.", outcome);
        }
        briefingDict["generatedAt"] = result.GeneratedAt;
        briefingDict["model"] = result.Model;
        briefingDict["usedFallback"] = result.UsedFallback;
        briefingDict["cached"] = result.Cached;

        return new { briefing = briefingDict };
    }

    public async Task<object> AnalyzeImportAsync(AnalyzeImportRequest body, CancellationToken ct)
    {
        if (body.Sheets is null || body.Sheets.Count == 0)
        {
            throw new GeminiApiException(
                400,
                "Envie ao menos uma aba ou tabela com amostras para análise.");
        }

        // Schema only. Never forward filenames, sheet names or row values.
        var sanitizedSheets = body.Sheets.Take(8).Select((sheet, index) => new
        {
            sheetName = $"Planilha {index + 1}",
            headers = (sheet.Headers ?? []).Take(40).Select(value => (value ?? "").Trim())
                .Where(value => value.Length is > 0 and <= 80 && !value.Any(char.IsControl)
                    && !value.Contains('@') && !Regex.IsMatch(value, @"\d{5}")).ToArray(),
            rowCount = Math.Max(0, sheet.RowCount ?? 0)
        }).ToArray();

        var prompt = string.Join('\n',
        [
            "Analise apenas o esquema de colunas. Não há valores de linhas. Preserve os identificadores Planilha N. Marque como incerto o que não puder inferir.",
            $"Abas / tabelas encontradas: {JsonSerializer.Serialize(sanitizedSheets)}",
            "Identifique a provável origem do arquivo (ex: B3 / Área do Investidor, Investidor10, Kinvo, StatusInvest, nota de corretora ou planilha pessoal) e, para CADA aba, determine:",
            "1) category: \"transactions\" (negociações/compras/vendas/aportes), \"positions\" (posição consolidada de carteira/saldos), \"dividends\" (proventos/dividendos/JCP/rendimentos), \"custom_products\" (previdência privada VGBL/PGBL, fundos ou renda fixa customizada com curva de juros), ou \"ignore\" (se for capa/resumo vazio/metadados).",
            "2) columnMap: mapeie cada campo normalizado para o NOME EXATO de uma das colunas presentes em \"headers\" daquela aba, ou null se a coluna não existir. Nunca invente nomes de colunas que não estejam em headers.",
            "3) defaultAssetClass, defaultTransactionType e currency (\"BRL\" ou \"USD\") somente quando explícito nas colunas.",
            "4) notes: observação curta e prática em português explicando o mapeamento proposto."
        ]);

        var nullableString = new { type = "STRING", nullable = true };
        var schema = new
        {
            type = "OBJECT",
            properties = new
            {
                detectedSource = new { type = "STRING", description = "Origem provável do arquivo (ex: Investidor10, B3, Planilha Pessoal)." },
                summary = new { type = "STRING", description = "Resumo curto em 1 a 2 frases do que a IA identificou no arquivo." },
                sheets = new
                {
                    type = "ARRAY",
                    items = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            sheetName = new { type = "STRING" },
                            category = new { type = "STRING", @enum = new[] { "transactions", "positions", "dividends", "custom_products", "ignore" } },
                            confidence = new { type = "STRING", @enum = new[] { "alta", "media", "baixa" } },
                            notes = new { type = "STRING" },
                            currency = new { type = "STRING", @enum = new[] { "BRL", "USD" } },
                            defaultAssetClass = new
                            {
                                type = "STRING",
                                @enum = new[] { "Ações BR", "FIIs", "Stocks EUA", "Tesouro", "Renda Fixa", "Previdência / Outros", "auto" }
                            },
                            defaultTransactionType = new
                            {
                                type = "STRING",
                                @enum = new[] { "Compra", "Venda", "Aporte", "Retirada", "Dividendo", "Rendimento", "JCP", "Taxa/Corretagem", "auto" }
                            },
                            columnMap = new
                            {
                                type = "OBJECT",
                                properties = new
                                {
                                    date = nullableString,
                                    ticker = nullableString,
                                    name = nullableString,
                                    type = nullableString,
                                    assetClass = nullableString,
                                    quantity = nullableString,
                                    unitPrice = nullableString,
                                    totalValue = nullableString,
                                    fees = nullableString,
                                    institution = nullableString,
                                    yieldCurve = nullableString,
                                    taxRegime = nullableString,
                                    notes = nullableString
                                },
                                required = new[]
                                {
                                    "date", "ticker", "name", "type", "assetClass", "quantity", "unitPrice",
                                    "totalValue", "fees", "institution", "yieldCurve", "taxRegime", "notes"
                                }
                            }
                        },
                        required = new[]
                        {
                            "sheetName", "category", "confidence", "notes", "currency",
                            "defaultAssetClass", "defaultTransactionType", "columnMap"
                        }
                    }
                }
            },
            required = new[] { "detectedSource", "summary", "sheets" }
        };

        var result = await RunResilientGeminiJsonAsync(
            prompt,
            "Você é um especialista em integração de dados financeiros brasileiros (B3, CEI/Área do Investidor, Investidor10, StatusInvest, Kinvo, corretoras e previdência privada). Mapeie colunas rigorosamente usando apenas os nomes exatos existentes em headers.",
            schema,
            ct);

        return new
        {
            proposal = RestoreSheetNames(result.Data, body.Sheets),
            coverage = new { sheets = sanitizedSheets.Length, sampleRows = 0, schemaOnly = true },
            model = result.Model,
            usedFallback = result.UsedFallback,
            generatedAt = result.GeneratedAt
        };
    }

    private static System.Text.Json.Nodes.JsonNode RestoreSheetNames(JsonElement data, List<ImportSheetSample> sheets)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(data.GetRawText());
        if (root?["sheets"] is not System.Text.Json.Nodes.JsonArray mappings)
            throw new GeminiApiException(502, "Proposta de importação inválida.");
        foreach (var mapping in mappings)
        {
            var name = mapping?["sheetName"]?.ToString();
            var index = Enumerable.Range(0, Math.Min(8, sheets.Count)).FirstOrDefault(i => name == $"Planilha {i + 1}", -1);
            if (index < 0) throw new GeminiApiException(502, "Aba desconhecida na proposta.");
            mapping!["sheetName"] = sheets[index].SheetName ?? name;
        }
        return root;
    }

    /// <summary>Recusa do provedor. Guarda só códigos: a mensagem e o corpo podem repetir dados do pedido.</summary>
    private sealed class ProviderRejection(HttpStatusCode code, string? status, string? reason)
        : HttpRequestException($"HTTP {(int)code}", null, code)
    {
        public string? Status { get; } = status;
        public string? Reason { get; } = reason;

        // Uma chave inválida chega como 400, não como 401 ou 403.
        public bool RefusesCredentials =>
            StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden ||
            Reason?.StartsWith("API_KEY_", StringComparison.Ordinal) == true;
    }

    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]{0,63}\z")]
    private static partial Regex ProviderCodeRegex();

    private static ProviderRejection ReadRejection(HttpStatusCode code, string body)
    {
        static string? Code(JsonElement source, string name) =>
            source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() is { } text && ProviderCodeRegex().IsMatch(text) ? text : null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.Object)
                return new(code, null, null);
            var reason = error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array
                ? details.EnumerateArray().Select(detail => Code(detail, "reason")).FirstOrDefault(value => value is not null)
                : null;
            // O provedor informa a chave vazada só no texto.
            if (reason is null && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                message.GetString()!.Contains("reported as leaked", StringComparison.OrdinalIgnoreCase))
                reason = "API_KEY_LEAKED";
            return new(code, Code(error, "status"), reason);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new(code, null, null);
        }
    }

    private void LogFailure(string model, Exception error)
    {
        if (error is ProviderRejection rejection)
            _logger.Log(rejection.RefusesCredentials ? LogLevel.Error : LogLevel.Warning,
                "Gemini recusou o pedido ao modelo {Model}: HTTP {StatusCode}, {Status}, motivo {Reason}.",
                model, (int)rejection.StatusCode!, rejection.Status ?? "sem código", rejection.Reason ?? "não informado");
        else
            _logger.LogWarning("Falha na chamada ao modelo {Model}: {ErrorType}.", model, error.GetType().Name);
    }

    // O nível aceito varia por modelo. Um modelo trocado por configuração usa o padrão do provedor.
    private static object GenerationConfig(string model, object responseSchema)
    {
        var level = model switch
        {
            "gemini-4-hydrogen" => "low",
            "gemini-3.5-flash-lite" => "minimal",
            _ => null
        };
        return level is null
            ? new { responseMimeType = "application/json", responseSchema }
            : new { responseMimeType = "application/json", responseSchema, thinkingConfig = new { thinkingLevel = level } };
    }

    private async Task<GeminiJsonResult> RunResilientGeminiJsonAsync(
        string prompt,
        string systemInstruction,
        object responseSchema,
        CancellationToken ct)
    {
        var apiKey = _key();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new GeminiApiException(
                503,
                "GEMINI_API_KEY não configurada no servidor .NET 10. Defina a variável de ambiente GEMINI_API_KEY no Cloud Run / Secret Manager.");
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var skipPrimary = Interlocked.Read(ref _primaryCooldownUntilMs) > nowMs;
        var steps = new List<(string Model, int Retries, TimeSpan Timeout, bool IsPrimary)>();
        if (!skipPrimary)
        {
            steps.Add((PrimaryModel, 1, TimeSpan.FromSeconds(7), true));
        }
        steps.Add((FallbackModel, 2, TimeSpan.FromSeconds(14), false));

        Exception? lastError = null;
        var client = _httpClientFactory.CreateClient("GeminiUpstream");

        foreach (var step in steps)
        {
            for (var attempt = 1; attempt <= step.Retries; attempt++)
            {
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(step.Timeout);

                    var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(step.Model)}:generateContent";
                    var payload = new
                    {
                        systemInstruction = new
                        {
                            parts = new[] { new { text = systemInstruction } }
                        },
                        contents = new[]
                        {
                            new
                            {
                                role = "user",
                                parts = new[] { new { text = prompt } }
                            }
                        },
                        generationConfig = GenerationConfig(step.Model, responseSchema)
                    };

                    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                    };
                    // Pass API key exclusively via header (never query string)
                    req.Headers.Add("x-goog-api-key", apiKey);

                    using var res = await client.SendAsync(req, timeoutCts.Token);
                    var rawBody = await res.Content.ReadAsStringAsync(timeoutCts.Token);

                    if (!res.IsSuccessStatusCode)
                    {
                        throw ReadRejection(res.StatusCode, rawBody);
                    }

                    using var doc = JsonDocument.Parse(rawBody);
                    var rawText = ExtractCandidateText(doc.RootElement);
                    if (string.IsNullOrWhiteSpace(rawText))
                    {
                        throw new InvalidOperationException("A IA retornou uma resposta vazia.");
                    }

                    var parsed = ParseCleanJson(rawText);
                    var generatedAt = DateTimeOffset.UtcNow.ToString("O");
                    var usedFallback = !step.IsPrimary;

                    if (step.IsPrimary)
                    {
                        Interlocked.Exchange(ref _primaryCooldownUntilMs, 0);
                    }

                    ct.ThrowIfCancellationRequested();
                    return new GeminiJsonResult(parsed, step.Model, usedFallback, false, generatedAt);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    lastError = ex;
                    LogFailure(step.Model, ex);
                    var msg = ex.Message;
                    var isTransient = ex is TaskCanceledException or OperationCanceledException || TransientErrorRegex().IsMatch(msg);

                    if (step.IsPrimary && isTransient)
                    {
                        Interlocked.Exchange(
                            ref _primaryCooldownUntilMs,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + PrimaryCooldownMs);
                        break;
                    }

                    if (!isTransient)
                    {
                        if (!msg.Contains("404", StringComparison.OrdinalIgnoreCase) &&
                            !msg.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase))
                        {
                            throw MapFriendlyException(ex);
                        }
                        break;
                    }

                    if (attempt < step.Retries)
                    {
                        await Task.Delay(500 * attempt, ct);
                    }
                }
            }
        }

        throw MapFriendlyException(lastError ?? new InvalidOperationException("Não foi possível obter resposta dos modelos de IA no momento."));
    }

    private static string? ExtractCandidateText(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array ||
            candidates.GetArrayLength() == 0)
        {
            return null;
        }

        var first = candidates[0];
        if (!first.TryGetProperty("content", out var content) ||
            !content.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
            {
                sb.Append(tEl.GetString());
            }
        }

        return sb.ToString().Trim();
    }

    private static JsonElement ParseCleanJson(string rawText)
    {
        var trimmed = rawText.Trim();
        var match = MarkdownJsonFenceRegex().Match(trimmed);
        var candidate = match.Success ? match.Groups[1].Value.Trim() : trimmed;
        using var doc = JsonDocument.Parse(candidate);
        return doc.RootElement.Clone();
    }

    private static GeminiApiException MapFriendlyException(Exception ex)
    {
        if (ex is GeminiApiException gex) return gex;

        var raw = ex.Message ?? string.Empty;
        if (raw.Contains("GEMINI_API_KEY", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(503, "IA indisponível no momento.");
        }

        // Falha do servidor com o provedor. Um 403 aqui diria ao investidor que a conta dele não tem acesso.
        if (ex is ProviderRejection { RefusesCredentials: true })
        {
            return new GeminiApiException(503, "IA indisponível: o provedor recusou a chave ou o projeto do servidor.");
        }

        if (raw.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("quota", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(
                429,
                "Limite temporário de requisições da cota gratuita atingido. Aguarde alguns segundos e tente novamente.");
        }

        if (raw.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("high demand", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(
                503,
                "Os modelos gratuitos da IA estão com pico momentâneo de demanda (503). Tente novamente em alguns instantes.");
        }

        return new GeminiApiException(502, "Não foi possível processar a resposta da IA.");
    }
}

