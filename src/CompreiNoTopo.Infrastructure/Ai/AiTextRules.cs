using System.Globalization;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Infrastructure.Ai;

internal enum AiTextRule { Empty, TooLong, Money, Advice, Percent }

/// <summary>
/// Conferência do texto que veio do modelo. Diz a regra que reprovou e nunca troca um número nem corta.
/// Só a escrita do percentual é acertada, por <see cref="FormatPercents"/>, antes da conferência.
/// O app repete as mesmas expressões: uma mudança aqui pede a mesma mudança lá. A exceção é "por cento", que nunca sai daqui.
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

    /// <summary>
    /// Percentuais no padrão do produto: vírgula decimal e % colado ao número. Muda a escrita, nunca o valor.
    /// Em pontos percentuais só a vírgula muda. Número sem uma dessas unidades não é tocado.
    /// </summary>
    public static string FormatPercents(string text) => WrittenPercentRegex().Replace(text, m =>
    {
        var number = m.Groups[1].Value;
        if (DecimalPointRegex().IsMatch(number) && !ThousandsRegex().IsMatch(number)) number = number.Replace('.', ',');
        return number + (m.Groups[3].Success ? "%" : m.Groups[2].Value);
    });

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

    private const string PercentUnit = @"%|por\s*cento" + End;
    private const string PointsUnit = @"p\.\s*p\.?|pp" + End;

    [GeneratedRegex(@"([\d.,]*\d)\s*(?:" + PercentUnit + "|" + PointsUnit + ")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentRegex();

    // O grupo 2 é o que vem depois do número, e o 3 só existe quando é percentual.
    [GeneratedRegex(@"([\d.,]*\d)(\s*(?:(" + PercentUnit + ")|" + PointsUnit + @"|pontos?\s+percentua(?:l|is)" + End + "))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WrittenPercentRegex();

    [GeneratedRegex(@"\A\d+\.\d+\z")]
    private static partial Regex DecimalPointRegex();

    [GeneratedRegex(@"\A\d{1,3}(?:\.\d{3})+\z")]
    private static partial Regex ThousandsRegex();
}
