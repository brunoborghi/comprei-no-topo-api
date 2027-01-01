using System.Globalization;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Infrastructure.Ai;

internal enum AiTextRule { Empty, TooLong, Money, Advice, Percent }

/// <summary>
/// Conferência do texto que veio do modelo. Diz a regra que reprovou e nunca corrige nem corta.
/// O app repete as mesmas expressões: uma mudança aqui pede a mesma mudança lá.
/// </summary>
internal static partial class AiTextRules
{
    /// <summary>As cinco regras. <paramref name="allowed"/> são os números enviados ao modelo.</summary>
    public static AiTextRule? Check(string? text, int max, IEnumerable<double> allowed) =>
        CheckNote(text, max) ??
        (MoreAdviceRegex().IsMatch(text!) ? AiTextRule.Advice : PercentsWithin(text!, allowed) ? null : AiTextRule.Percent);

    /// <summary>As regras da nota da Travessia, que não leva os percentuais nem as recomendações acrescentadas depois.</summary>
    public static AiTextRule? CheckNote(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? AiTextRule.Empty
        : text.Length > max ? AiTextRule.TooLong
        : MoneyRegex().IsMatch(text) ? AiTextRule.Money
        : AdviceRegex().IsMatch(text) ? AiTextRule.Advice : null;

    private static bool PercentsWithin(string text, IEnumerable<double> allowed)
    {
        var found = PercentRegex().Matches(text);
        if (found.Count == 0) return true;
        var known = allowed.Where(n => double.IsFinite(n) && Math.Abs(n) < 1e12).SelectMany(n =>
        {
            var number = Math.Abs((decimal)n);
            return Enumerable.Range(0, 3).Select(places => Math.Round(number, places, MidpointRounding.AwayFromZero));
        }).ToHashSet();
        return found.All(m => Read(m.Groups[1].Value) is { } number && known.Contains(number));
    }

    // Em português o ponto separa milhares. Fora desse formato ele é lido como decimal, que o modelo às vezes escreve.
    private static decimal? Read(string text)
    {
        var plain = text.Contains(',') || ThousandsRegex().IsMatch(text) ? text.Replace(".", "").Replace(',', '.') : text;
        return decimal.TryParse(plain, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private const string Start = @"(?<![\p{L}\p{N}])";
    private const string End = @"(?![\p{L}\p{N}])";
    private const string Numeral =
        @"(?:[\d.,]*\d|um|uma|dois|duas|três|quatro|cinco|seis|sete|oito|nove|dez|onze|doze|treze|quatorze|catorze|quinze|" +
        "dezesseis|dezessete|dezoito|dezenove|vinte|trinta|quarenta|cinquenta|sessenta|setenta|oitenta|noventa|cem|cento|" +
        "duzentos|trezentos|quatrocentos|quinhentos|seiscentos|setecentos|oitocentos|novecentos|mil|milhão|milhões|bilhão|bilhões|mi|bi)";
    private const string Currency = "(?:real|reais|dólar|dólares|dolar|dolares|centavo|centavos|brl|usd)";

    private const string Numerals = Numeral + @"(?:\s+(?:e\s+)?" + Numeral + ")*";

    /// <summary>O texto do titular sem valor em dinheiro nem quantidade de ativos, para ir ao modelo.</summary>
    public static string HideAmounts(string text) => AmountRegex().Replace(text, "[omitido]");

    [GeneratedRegex(@"(?:US|R)?\$(?:\s*" + Numerals + ")?|" + Start + Numerals + @"\s*(?:de\s+)?" + Currency + End + "|" +
        Start + Currency + @"\s*" + Numerals + End + "|" +
        Start + @"[\d.,]*\d(?:\s+mil)?\s+(?:ações|ação|cotas?|papéis|papel|unidades?|títulos?|units?)" + End,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AmountRegex();

    // O cifrão reprova sozinho. O nome da moeda, só junto de número: "ganhos reais" não é dinheiro.
    [GeneratedRegex(@"\$|" + Start + Numeral + @"\s*(?:de\s+)?" + Currency + End + "|" + Start + Currency + @"\s*" + Numeral + End,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MoneyRegex();

    [GeneratedRegex(Start + @"(?:compre|venda|recomendo|recomendamos|deve\s+comprar|deve\s+vender|preço[\s\-\u2010-\u2015]*alvo)" + End,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdviceRegex();

    [GeneratedRegex(Start + @"(?:mantenha|reduza|aumente\s+(?:a|sua)\s+posição|vale\s+(?:a\s+pena\s+)?(?:comprar|vender))" + End,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MoreAdviceRegex();

    [GeneratedRegex(@"([\d.,]*\d)\s*(?:%|p\.\s*p\.?|pp(?![\p{L}\p{N}]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"\A\d{1,3}(?:\.\d{3})+\z")]
    private static partial Regex ThousandsRegex();
}
