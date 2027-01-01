using CompreiNoTopo.Infrastructure.Ai;
using Xunit;

namespace CompreiNoTopo.Tests.Insights;

/// openspec/changes/jornada-de-ia/design.md, section 4.
public sealed class AiTextRulesTests
{
    private static readonly double[] Sent = [31.47, -25, 0.05, 1234.5];

    private static string? Rule(string? text, int max = 280) => AiTextRules.Check(text, max, Sent)?.ToString();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public void EmptyTextIsRefused(string? text) => Assert.Equal("Empty", Rule(text));

    [Fact]
    public void TheSizeOfTheFieldIsTheLimit()
    {
        Assert.Null(Rule(new string('a', 120), 120));
        Assert.Equal("TooLong", Rule(new string('a', 121), 120));
    }

    [Theory]
    [InlineData("Rendeu R$ 10.")]
    [InlineData("Foram dois mil reais.")]
    [InlineData("Foram US$50")]
    [InlineData("Caiu 30 centavos.")]
    public void MoneyIsRefused(string text) => Assert.Equal("Money", Rule(text));

    [Theory]
    [InlineData("Compre na queda.")]
    [InlineData("Recomendo paciência.")]
    [InlineData("Mantenha o ativo.")]
    [InlineData("Reduza o peso.")]
    [InlineData("Aumente a posição.")]
    [InlineData("AUMENTE  SUA POSIÇÃO.")]
    [InlineData("vale a pena vender parte")]
    [InlineData("Vale comprar mais.")]
    public void AdviceIsRefused(string text) => Assert.Equal("Advice", Rule(text));

    [Theory]
    [InlineData("A posição aumentou e o ganho foi real.")]
    [InlineData("O peso foi mantido. Vale a pena acompanhar.")]
    [InlineData("São 3 ativos em 12 meses, sem percentual.")]
    public void TextThatOnlyResemblesARefusedOneIsAccepted(string text) => Assert.Null(Rule(text));

    [Theory]
    [InlineData("31%")]
    [InlineData("31,5%")]
    [InlineData("31.5 %")]
    [InlineData("31,47%")]
    [InlineData("31,50%")]
    [InlineData("caiu 25%")]
    [InlineData("caiu -25 p.p.")]
    [InlineData("caiu 25,0 p. p.")]
    [InlineData("0,1%")]
    [InlineData("1.234,5%")]
    [InlineData("1.235%")]
    [InlineData("entre 31% e 25%")]
    [InlineData("31,5 por cento")]
    [InlineData("31.5 porcento")]
    public void APercentageThatWasSentIsAcceptedRounded(string text) => Assert.Null(Rule(text));

    [Theory]
    [InlineData("40%")]
    [InlineData("31,4%")]
    [InlineData("32%")]
    [InlineData("31,471%")]
    [InlineData("31% e depois 40%")]
    [InlineData("40 p.p.")]
    [InlineData("40pp")]
    [InlineData("40 por cento")]
    [InlineData("31.4 porcento")]
    [InlineData("1.234%")]
    [InlineData("1.2.3%")]
    [InlineData("99999999999999999999999999999999999999%")]
    public void APercentageThatWasNotSentIsRefused(string text) => Assert.Equal("Percent", Rule(text));

    [Fact]
    public void WithNoNumberSentNoPercentageIsAccepted()
    {
        Assert.Equal(AiTextRule.Percent, AiTextRules.Check("0%", 280, []));
        Assert.Equal(AiTextRule.Percent, AiTextRules.Check("1%", 280, [double.NaN, double.PositiveInfinity, double.MaxValue]));
        Assert.Null(AiTextRules.Check("Sem número.", 280, []));
    }

    [Theory]
    [InlineData("25.5 porcento", "25,5%")]
    [InlineData("25.5%", "25,5%")]
    [InlineData("25,5 por cento", "25,5%")]
    [InlineData("25,5 Por  Cento", "25,5%")]
    [InlineData("25,5\u00a0%", "25,5%")]
    [InlineData("25 por cento", "25%")]
    [InlineData("1234.5%", "1234,5%")]
    [InlineData("Caiu -25.5 porcento.", "Caiu -25,5%.")]
    [InlineData("De 31.47% para 25.5 por cento, em 12 meses.", "De 31,47% para 25,5%, em 12 meses.")]
    [InlineData("Ficou 11.5 p.p. acima.", "Ficou 11,5 p.p. acima.")]
    [InlineData("Ficou 11.5 pontos percentuais acima.", "Ficou 11,5 pontos percentuais acima.")]
    public void APercentageIsWrittenInPortuguese(string text, string written)
    {
        Assert.Equal(written, AiTextRules.FormatPercents(text));
        Assert.Equal(written, AiTextRules.FormatPercents(written));
    }

    [Theory]
    [InlineData("")]
    [InlineData("25%")]
    [InlineData("-25,5%")]
    [InlineData("1.234,5%")]
    [InlineData("1.235%")]
    [InlineData("1.2.3%")]
    [InlineData("-6 p.p. e 3pp")]
    [InlineData("Em 31.12.2026, ABCD3 e TEST11 no 3T26, com 1.5 de dívida.")]
    [InlineData("Cinco centos por centímetro: 25 por centímetro.")]
    public void WhatIsNotAPercentageOrIsAlreadyRightIsKept(string text) => Assert.Equal(text, AiTextRules.FormatPercents(text));

    [Theory]
    [InlineData("31.5 porcento", null)]
    [InlineData("31.5%", null)]
    [InlineData("31,5 por cento", null)]
    [InlineData("1.235%", null)]
    [InlineData("31.4 porcento", "Percent")]
    [InlineData("40 por cento", "Percent")]
    [InlineData("1.234%", "Percent")]
    public void WritingItInPortugueseDoesNotChangeTheCheck(string text, string? rule)
    {
        Assert.Equal(rule, Rule(text));
        Assert.Equal(rule, Rule(AiTextRules.FormatPercents(text)));
    }

    /// The note of the Travessia has the same result as before for the same text.
    [Theory]
    [InlineData("Mantenha o ritmo, são 40%.")]
    [InlineData("Vale a pena vender parte.")]
    public void TheNoteDoesNotGainTheNewRules(string text)
    {
        Assert.Null(AiTextRules.CheckNote(text, 280));
        Assert.NotNull(AiTextRules.Check(text, 280, []));
    }
}
