using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Ai;

public sealed class GeminiApiException : Exception
{
    public int StatusCode { get; }

    public GeminiApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

public sealed record GeminiJsonResult(
    JsonElement Data,
    string Model,
    bool UsedFallback,
    bool Cached,
    string GeneratedAt);

public sealed partial class GeminiAiService
{
    private const long PrimaryCooldownMs = 5 * 60 * 1000;
    private const int MaxCacheEntries = 120;

    private sealed record AiCacheEntry(
        JsonElement Data,
        string Model,
        bool UsedFallback,
        string GeneratedAt,
        long ExpiresAtMs);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ConcurrentDictionary<string, AiCacheEntry> _cache = new(StringComparer.Ordinal);
    private long _primaryCooldownUntilMs;

    public string PrimaryModel { get; }
    public string FallbackModel { get; }

    public GeminiAiService(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
        PrimaryModel = Environment.GetEnvironmentVariable("GEMINI_PRIMARY_MODEL")?.Trim() is { Length: > 0 } p
            ? p
            : "gemini-2.5-flash";
        FallbackModel = Environment.GetEnvironmentVariable("GEMINI_FALLBACK_MODEL")?.Trim() is { Length: > 0 } f
            ? f
            : "gemini-2.5-flash-lite";
    }

    public static string? GetApiKey()
    {
        var key = Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim();
        return string.IsNullOrWhiteSpace(key) || key == "MY_GEMINI_API_KEY" ? null : key;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(GetApiKey());

    public bool IsPrimaryInCooldown =>
        Interlocked.Read(ref _primaryCooldownUntilMs) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public object GetStatus()
    {
        PruneExpiredCache();
        return new
        {
            configured = IsConfigured,
            primaryModel = PrimaryModel,
            fallbackModel = FallbackModel,
            primaryInCooldown = IsPrimaryInCooldown,
            tier = "free",
            cacheEntries = _cache.Count
        };
    }

    [GeneratedRegex(@"^```(?:json)?\s*([\s\S]*?)\s*```$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MarkdownJsonFenceRegex();

    [GeneratedRegex(@"503|429|500|502|504|UNAVAILABLE|RESOURCE_EXHAUSTED|high demand|overloaded|timeout|aborted", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TransientErrorRegex();

    public async Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct)
    {
        var ticker = (body.Ticker ?? string.Empty).Trim().ToUpperInvariant();
        var name = (body.Name ?? string.Empty).Trim();
        if (name.Length > 100) name = name[..100];
        var assetClass = (body.AssetClass ?? string.Empty).Trim();
        if (assetClass.Length > 40) assetClass = assetClass[..40];

        if (!MarketProxyService.IsSafeSymbol(ticker) || string.IsNullOrWhiteSpace(name))
        {
            throw new GeminiApiException(StatusCodes.Status400BadRequest, "ParÃ¢metros do ativo invÃ¡lidos para anÃ¡lise.");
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
            $"CotaÃ§Ã£o atual: {currency} {priceText}.",
            $"Score do checklist local: {scoreText}/100.",
            $"Indicadores fundamentalistas: {fundamentalsJson}.",
            $"Valuation (Graham e Bazin): {valuationJson}.",
            $"Resumo DRE 5 anos: {dreJson}.",
            "Responda em portuguÃªs brasileiro claro, objetivo e tÃ©cnico, sem recomendaÃ§Ã£o direta de compra ou venda, focando em leitura de mÃºltiplos, qualidade operacional, sustentabilidade de proventos e principais riscos."
        ]);

        var priceTag = body.Price.HasValue && double.IsFinite(body.Price.Value)
            ? body.Price.Value.ToString("F1", CultureInfo.InvariantCulture)
            : "na";

        var schema = new
        {
            type = "OBJECT",
            properties = new
            {
                summary = new { type = "STRING", description = "Resumo executivo da tese e momento do ativo em 2 a 3 frases." },
                strengths = new { type = "ARRAY", items = new { type = "STRING" }, description = "Lista de 3 pontos fortes objetivos baseados nos indicadores." },
                risks = new { type = "ARRAY", items = new { type = "STRING" }, description = "Lista de 3 riscos ou pontos de atenÃ§Ã£o objetivos." },
                valuationRead = new { type = "STRING", description = "Leitura direta de preÃ§o justo (Graham/Bazin) e mÃºltiplos atuais." },
                dividendRead = new { type = "STRING", description = "Leitura sobre consistÃªncia e sustentabilidade de proventos." },
                verdictLabel = new { type = "STRING", description = "ClassificaÃ§Ã£o educacional curta (ex: Qualidade com Desconto, Qualidade a PreÃ§o Justo, Foco em Renda, AtenÃ§Ã£o ao Valuation)." }
            },
            required = new[] { "summary", "strengths", "risks", "valuationRead", "dividendRead", "verdictLabel" }
        };

        var result = await RunResilientGeminiJsonAsync(
            prompt,
            "VocÃª Ã© um analista CNPI educacional de uma plataforma financeira brasileira. Produza anÃ¡lises concisas, rigorosas e imparciais baseadas estritamente nos indicadores fornecidos. Nunca invente nÃºmeros que nÃ£o foram informados; quando um indicador for null/N/D, reconheÃ§a a ausÃªncia.",
            schema,
            cacheKey: $"analyze-asset:{ticker}:{priceTag}",
            cacheTtl: TimeSpan.FromMinutes(15),
            forceRefresh: body.ForceRefresh == true,
            ct);

        return new
        {
            analysis = result.Data,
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
            "Elabore o Resumo DiÃ¡rio Inteligente do Mercado para um investidor brasileiro.",
            $"Manchetes recentes do mercado: {JsonSerializer.Serialize(headlines)}.",
            $"Ãndices globais atuais: {indicesJson}.",
            $"Expectativas Boletim Focus BCB: {focusJson}.",
            $"Ativos na carteira do investidor: {(portfolioTickers.Count > 0 ? string.Join(", ", portfolioTickers) : "Carteira diversificada")}.",
            $"AlocaÃ§Ã£o aproximada por classe: {allocationJson}.",
            "Responda em portuguÃªs brasileiro claro, analÃ­tico, direto e educacional, sem recomendaÃ§Ãµes diretas de compra ou venda. Conecte o cenÃ¡rio macro (juros, inflaÃ§Ã£o, cÃ¢mbio, bolsa global) com o perfil da carteira informada."
        ]);

        var firstHeadline = headlines.Count > 0 ? (headlines[0].Length > 40 ? headlines[0][..40] : headlines[0]) : string.Empty;
        var cacheSig = $"{string.Join(',', portfolioTickers.Take(6))}|{firstHeadline}";

        var schema = new
        {
            type = "OBJECT",
            properties = new
            {
                headline = new { type = "STRING", description = "Manchete curta de 1 frase sintetizando o dia de mercado." },
                summary = new { type = "STRING", description = "Resumo executivo de 2 a 3 frases conectando Brasil, EUA e juros." },
                sentiment = new
                {
                    type = "STRING",
                    @enum = new[] { "Construtivo", "Neutro", "Cauteloso", "VolÃ¡til" },
                    description = "TermÃ´metro de humor do mercado hoje."
                },
                macroHighlights = new { type = "ARRAY", items = new { type = "STRING" }, description = "3 pontos-chave objetivos sobre macroeconomia, bolsa e juros." },
                portfolioImpact = new { type = "STRING", description = "Leitura prÃ¡tica de como o cenÃ¡rio de hoje conversa com os ativos e classes da carteira do investidor." },
                watchToday = new { type = "ARRAY", items = new { type = "STRING" }, description = "3 pontos de atenÃ§Ã£o ou gatilhos para acompanhar nos prÃ³ximos pregÃµes." }
            },
            required = new[] { "headline", "summary", "sentiment", "macroHighlights", "portfolioImpact", "watchToday" }
        };

        var result = await RunResilientGeminiJsonAsync(
            prompt,
            "VocÃª Ã© o estrategista-chefe educacional de uma plataforma brasileira de investimentos. Produza um briefing diÃ¡rio conciso, realista e objetivo baseado exclusivamente nos dados recebidos.",
            schema,
            cacheKey: $"market-briefing:{cacheSig}",
            cacheTtl: TimeSpan.FromMinutes(10),
            forceRefresh: body.ForceRefresh == true,
            ct);

        // Merge result.Data properties + metadata under "briefing" to match Node.js 1:1
        var briefingDict = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (result.Data.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in result.Data.EnumerateObject())
            {
                briefingDict[prop.Name] = prop.Value.Clone();
            }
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
                StatusCodes.Status400BadRequest,
                "Envie ao menos uma aba ou tabela com amostras para anÃ¡lise.");
        }

        var fileName = string.IsNullOrWhiteSpace(body.FileName) ? "arquivo" : body.FileName.Trim();
        if (fileName.Length > 120) fileName = fileName[..120];
        var fileType = string.IsNullOrWhiteSpace(body.FileType) ? "csv" : body.FileType.Trim();
        if (fileType.Length > 20) fileType = fileType[..20];

        var sanitizedSheets = body.Sheets.Take(8).Select((s, idx) =>
        {
            var sheetName = string.IsNullOrWhiteSpace(s.SheetName) ? $"Planilha {idx + 1}" : s.SheetName.Trim();
            if (sheetName.Length > 60) sheetName = sheetName[..60];

            var headers = (s.Headers ?? [])
                .Take(40)
                .Select(h => (h ?? string.Empty).Trim())
                .Select(h => h.Length > 80 ? h[..80] : h)
                .ToList();

            var rowCount = Math.Max(0, s.RowCount ?? 0);
            var sampleRows = (s.SampleRows ?? [])
                .Take(12)
                .Select(row =>
                {
                    var outRow = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (row is null) return outRow;
                    foreach (var h in headers.Take(24))
                    {
                        if (row.TryGetValue(h, out var val) && val.ValueKind != JsonValueKind.Null && val.ValueKind != JsonValueKind.Undefined)
                        {
                            var str = val.ValueKind == JsonValueKind.String ? val.GetString() ?? string.Empty : val.ToString();
                            str = str.Trim();
                            if (!string.IsNullOrEmpty(str))
                            {
                                outRow[h] = str.Length > 100 ? str[..100] : str;
                            }
                        }
                    }
                    return outRow;
                })
                .ToList();

            return new { sheetName, headers, rowCount, sampleRows };
        }).ToList();

        var prompt = string.Join('\n',
        [
            $"VocÃª recebeu a estrutura e amostras do arquivo \"{fileName}\" (tipo: {fileType}) exportado pelo investidor.",
            $"Abas / tabelas encontradas: {JsonSerializer.Serialize(sanitizedSheets)}",
            "Identifique a provÃ¡vel origem do arquivo (ex: B3 / Ãrea do Investidor, Investidor10, Kinvo, StatusInvest, nota de corretora ou planilha pessoal) e, para CADA aba, determine:",
            "1) category: \"transactions\" (negociaÃ§Ãµes/compras/vendas/aportes), \"positions\" (posiÃ§Ã£o consolidada de carteira/saldos), \"dividends\" (proventos/dividendos/JCP/rendimentos), \"custom_products\" (previdÃªncia privada VGBL/PGBL, fundos ou renda fixa customizada com curva de juros), ou \"ignore\" (se for capa/resumo vazio/metadados).",
            "2) columnMap: mapeie cada campo normalizado para o NOME EXATO de uma das colunas presentes em \"headers\" daquela aba, ou null se a coluna nÃ£o existir. Nunca invente nomes de colunas que nÃ£o estejam em headers.",
            "3) defaultAssetClass, defaultTransactionType e currency (\"BRL\" ou \"USD\") conforme o conteÃºdo das amostras.",
            "4) notes: observaÃ§Ã£o curta e prÃ¡tica em portuguÃªs explicando o mapeamento proposto."
        ]);

        var nullableString = new { type = "STRING", nullable = true };
        var schema = new
        {
            type = "OBJECT",
            properties = new
            {
                detectedSource = new { type = "STRING", description = "Origem provÃ¡vel do arquivo (ex: Investidor10, B3, Planilha Pessoal)." },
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
                                @enum = new[] { "AÃ§Ãµes BR", "FIIs", "Stocks EUA", "Tesouro", "Renda Fixa", "PrevidÃªncia / Outros", "auto" }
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
            "VocÃª Ã© um especialista em integraÃ§Ã£o de dados financeiros brasileiros (B3, CEI/Ãrea do Investidor, Investidor10, StatusInvest, Kinvo, corretoras e previdÃªncia privada). Mapeie colunas rigorosamente usando apenas os nomes exatos existentes em headers.",
            schema,
            cacheKey: null,
            cacheTtl: null,
            forceRefresh: true,
            ct);

        return new
        {
            proposal = result.Data,
            model = result.Model,
            usedFallback = result.UsedFallback,
            generatedAt = result.GeneratedAt
        };
    }

    private async Task<GeminiJsonResult> RunResilientGeminiJsonAsync(
        string prompt,
        string systemInstruction,
        object responseSchema,
        string? cacheKey,
        TimeSpan? cacheTtl,
        bool forceRefresh,
        CancellationToken ct)
    {
        var apiKey = GetApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new GeminiApiException(
                StatusCodes.Status503ServiceUnavailable,
                "GEMINI_API_KEY nÃ£o configurada no servidor .NET 10. Defina a variÃ¡vel de ambiente GEMINI_API_KEY no Cloud Run / Secret Manager.");
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!string.IsNullOrWhiteSpace(cacheKey) && !forceRefresh && _cache.TryGetValue(cacheKey, out var hit))
        {
            if (hit.ExpiresAtMs > nowMs)
            {
                return new GeminiJsonResult(hit.Data.Clone(), hit.Model, hit.UsedFallback, true, hit.GeneratedAt);
            }
            _cache.TryRemove(cacheKey, out _);
        }

        var skipPrimary = Interlocked.Read(ref _primaryCooldownUntilMs) > nowMs;
        var steps = new List<(string Model, int Retries, TimeSpan Timeout, bool IsPrimary)>();
        if (!skipPrimary)
        {
            steps.Add((PrimaryModel, 1, TimeSpan.FromSeconds(14), true));
        }
        steps.Add((FallbackModel, 2, TimeSpan.FromSeconds(18), false));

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
                        generationConfig = new
                        {
                            responseMimeType = "application/json",
                            responseSchema,
                            temperature = 0.2
                        }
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
                        throw new HttpRequestException($"HTTP {(int)res.StatusCode}: {rawBody[..Math.Min(rawBody.Length, 400)]}", null, res.StatusCode);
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

                    if (!string.IsNullOrWhiteSpace(cacheKey) && cacheTtl.HasValue && cacheTtl.Value > TimeSpan.Zero)
                    {
                        PruneExpiredCache();
                        if (_cache.Count >= MaxCacheEntries)
                        {
                            var oldest = _cache.OrderBy(kv => kv.Value.ExpiresAtMs).FirstOrDefault().Key;
                            if (oldest is not null) _cache.TryRemove(oldest, out _);
                        }
                        _cache[cacheKey] = new AiCacheEntry(
                            parsed.Clone(),
                            step.Model,
                            usedFallback,
                            generatedAt,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)cacheTtl.Value.TotalMilliseconds);
                    }

                    return new GeminiJsonResult(parsed, step.Model, usedFallback, false, generatedAt);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    lastError = ex;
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

        throw MapFriendlyException(lastError ?? new InvalidOperationException("NÃ£o foi possÃ­vel obter resposta dos modelos de IA no momento."));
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

    private void PruneExpiredCache()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in _cache)
        {
            if (kv.Value.ExpiresAtMs <= nowMs)
            {
                _cache.TryRemove(kv.Key, out _);
            }
        }
    }

    private static GeminiApiException MapFriendlyException(Exception ex)
    {
        if (ex is GeminiApiException gex) return gex;

        var raw = ex.Message ?? string.Empty;
        if (raw.Contains("GEMINI_API_KEY", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(StatusCodes.Status503ServiceUnavailable, raw);
        }

        if (raw.Contains("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(
                StatusCodes.Status403Forbidden,
                "Chave da API Gemini invÃ¡lida ou sem permissÃ£o. Verifique a chave configurada em GEMINI_API_KEY.");
        }

        if (raw.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("quota", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(
                StatusCodes.Status429TooManyRequests,
                "Limite temporÃ¡rio de requisiÃ§Ãµes da cota gratuita atingido. Aguarde alguns segundos e tente novamente.");
        }

        if (raw.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("high demand", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiApiException(
                StatusCodes.Status503ServiceUnavailable,
                "Os modelos gratuitos da IA estÃ£o com pico momentÃ¢neo de demanda (503). Tente novamente em alguns instantes.");
        }

        var clipped = raw.Length > 260 ? raw[..260] : raw;
        return new GeminiApiException(
            StatusCodes.Status502BadGateway,
            string.IsNullOrWhiteSpace(clipped) ? "Erro ao processar resposta da IA no servidor." : clipped);
    }
}

