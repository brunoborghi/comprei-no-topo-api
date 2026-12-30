namespace CompreiNoTopo.Domain.Enums;

public static class PortfolioConstants
{
    public const string RoleInvestor = "investor";
    public const string RoleAdmin = "admin";
    public const string ResetConfirmPhrase = "ZERAR";

    /// Listed on B3, and neither a real estate fund nor an ETF: FI-Infra, FI-Agro, FIP and FIDC.
    public const string ListedFunds = "Fundos Listados";

    public static readonly IReadOnlySet<string> ValidAssetClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Ações BR",
        "FIIs",
        "ETFs",
        "BDRs",
        ListedFunds,
        "Stocks EUA",
        "Cripto",
        "Tesouro",
        "Renda Fixa",
        "Previdência / Outros"
    };

    public static readonly IReadOnlySet<string> ValidTransactionTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Compra",
        "Venda",
        "Aporte",
        "Retirada",
        "Dividendo",
        "Rendimento",
        "JCP",
        "Taxa/Corretagem",
        "Desdobramento",
        "Grupamento",
        "Bonificação"
    };

    public static readonly IReadOnlySet<string> ValidTransactionGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Negociação",
        "Fluxo externo",
        "Renda",
        "Custo",
        "Evento corporativo",
        "Conversão"
    };

    public static string NormalizeAssetClass(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Ações BR";

        var trimmed = raw.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "ações br" or "acoes br" or "ações" or "acoes" => "Ações BR",
            "fiis" or "fii" or "fundos imobiliários" or "fundos imobiliarios" => "FIIs",
            "etfs" or "etf" or "etfs internacionais" or "etf internacional" => "ETFs",
            "bdrs" or "bdr" => "BDRs",
            "fundos listados" or "fundo listado" => ListedFunds,
            "stocks eua" or "stocks" or "ações eua" or "acoes eua" or "reits" or "reit" => "Stocks EUA",
            "cripto" or "criptomoedas" or "crypto" => "Cripto",
            "tesouro" or "tesouro direto" => "Tesouro",
            "renda fixa" or "cdb" or "lci" or "lca" or "rdb" or "debêntures" or "debentures" or "debênture" or "debenture" or "cri" or "cra" => "Renda Fixa",
            "previdência / outros" or "previdencia / outros" or "previdência" or "previdencia" or "previdência privada" or "previdencia privada" or "outros" => "Previdência / Outros",
            _ => ValidAssetClasses.Contains(trimmed) ? trimmed : "Ações BR"
        };
    }

    public static string NormalizeCurrency(string? raw, string? rawAssetClass = null)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var upper = raw.Trim().ToUpperInvariant();
            if (upper is "USD" or "US$" or "DÓLAR" or "DOLAR")
                return "USD";
            if (upper is "BRL" or "R$" or "REAL")
                return "BRL";
        }

        if (!string.IsNullOrWhiteSpace(rawAssetClass))
        {
            var lowerClass = rawAssetClass.Trim().ToLowerInvariant();
            if (lowerClass is "stocks eua" or "stocks" or "reits" or "reit" or "etfs internacionais" or "etf internacional")
                return "USD";
        }

        return "BRL";
    }

    public static readonly IReadOnlySet<string> ValidSnapshotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "macro",
        "treasury",
        "investor_flow",
        "dump_manifest"
    };
}
