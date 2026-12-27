using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class B3OfficialMarketDataServiceTests
{
    [Fact]
    public void SeparateFundUnitsFromReceiptsAndUnconfirmedDates()
    {
        var json = """
        {"cashDividends":[
            {"isinCode":"BRDEMOCTF001","rate":"0,8123456789","lastDatePrior":"30/04/2025","paymentDate":"14/05/2025","label":"RENDIMENTO"},
            {"isinCode":"BRDEMOR01M11","rate":"0,3","lastDatePrior":"30/04/2025","paymentDate":"14/05/2025","label":"RENDIMENTO"},
            {"rate":"0,22","approvedOn":"30/04/2025","paymentDate":"14/05/2025"},
            {"rate":"0,33","lastDatePrior":"30/04/2025","label":"AMORTIZAÇÃO"}]}
        """;
        var item = Assert.Single(B3OfficialMarketDataService.ParseFundDividendsJson("DEMO11", json));
        Assert.Equal(new DateOnly(2025, 4, 30), item.RecordDate);
        Assert.Equal(0.8123456789, item.AmountPerShare);
    }

    private static string BuildCotahistLine(string dateYyyyMmDd, string bdi, string ticker, decimal closePrice)
    {
        var chars = new string(' ', 245).ToCharArray();
        "01".CopyTo(0, chars, 0, 2);
        dateYyyyMmDd.CopyTo(0, chars, 2, 8);
        bdi.CopyTo(0, chars, 10, 2);
        var paddedTicker = ticker.PadRight(12);
        paddedTicker.CopyTo(0, chars, 12, 12);
        var rawClose = ((long)Math.Round(closePrice * 100m, MidpointRounding.AwayFromZero)).ToString("D13");
        rawClose.CopyTo(0, chars, 108, 13);
        return new string(chars);
    }

    [Fact]
    public void SpotReceiptsRequireUnitFactorCurrencyAndIsin()
    {
        var row = BuildCotahistLine("20250130", "34", "TEST34", 27.25m).ToCharArray();
        "010".CopyTo(0, row, 24, 3);
        "R$".CopyTo(0, row, 52, 2);
        "0000001".CopyTo(0, row, 210, 7);
        "BRTESTBDR007".CopyTo(0, row, 230, 12);
        var valid = new string(row);
        var bad = valid.Replace("20250130", "20250131").Replace("2725", "9999");
        using var input = new StringReader(string.Join("\n", valid, bad.Replace("BDR", "CTF"),
            bad.Remove(24, 3).Insert(24, "020"),
            bad.Replace("R$", "US"), bad.Remove(210, 7).Insert(210, "0001000"), bad[..121]));
        var result = B3OfficialMarketDataService.ParseCotahistStream(input);
        Assert.Equal(27.25, result["TEST34"]["2025-01"]);
    }

    [Fact]
    public void ParseCotahistStream_KeepsLastTradingDayClosePerMonthAndFiltersBdi()
    {
        var lines = new[]
        {
            "00COTAHIST.2025BOVESPA 20251230" + new string(' ', 214),
            BuildCotahistLine("20250115", "12", "HGRU11", 118.40m),
            BuildCotahistLine("20250131", "12", "HGRU11", 120.55m),
            BuildCotahistLine("20250228", "12", "HGRU11", 115.20m),
            BuildCotahistLine("20250110", "02", "PETR4", 36.10m),
            BuildCotahistLine("20250131", "02", "PETR4", 38.75m),
            BuildCotahistLine("20250131", "96", "PETR4F", 38.80m), // fractional ignored
            BuildCotahistLine("20250131", "78", "PETRA380", 1.25m), // option ignored
            "99COTAHIST.2025" + new string(' ', 230)
        };

        using var reader = new StringReader(string.Join('\n', lines));
        var parsed = B3OfficialMarketDataService.ParseCotahistStream(reader);

        Assert.Equal(2, parsed.Count);
        Assert.True(parsed.ContainsKey("HGRU11"));
        Assert.True(parsed.ContainsKey("PETR4"));
        Assert.False(parsed.ContainsKey("PETR4F"));
        Assert.False(parsed.ContainsKey("PETRA380"));

        Assert.Equal(120.55, parsed["HGRU11"]["2025-01"], precision: 2);
        Assert.Equal(115.20, parsed["HGRU11"]["2025-02"], precision: 2);
        Assert.Equal(38.75, parsed["PETR4"]["2025-01"], precision: 2);
    }

    [Fact]
    public void ParseCotahistStream_AppliesTickerFilter()
    {
        var lines = new[]
        {
            BuildCotahistLine("20250131", "12", "HGRU11", 120.55m),
            BuildCotahistLine("20250131", "02", "PETR4", 38.75m)
        };

        using var reader = new StringReader(string.Join('\n', lines));
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "HGRU11" };
        var parsed = B3OfficialMarketDataService.ParseCotahistStream(reader, filter);

        var single = Assert.Single(parsed);
        Assert.Equal("HGRU11", single.Key);
        Assert.Equal(120.55, single.Value["2025-01"], precision: 2);
    }

    [Fact]
    public void ParseFundDividendsJson_ExtractsHgru11DividendsAndDeduplicates()
    {
        const string json = """
        {
          "cashDividends": [
            { "rate": "0,9000", "lastDatePrior": "31/01/2025", "paymentDate": "14/02/2025", "label": "Rendimento" },
            { "rate": "0,9000", "lastDatePrior": "2025-01-31", "paymentDate": "2025-02-14", "label": "Rendimento" },
            { "rate": 0.95, "lastDatePrior": "28/02/2025", "paymentDate": "14/03/2025", "label": "Rendimento" }
          ]
        }
        """;

        var events = B3OfficialMarketDataService.ParseFundDividendsJson("HGRU11", json);

        Assert.Equal(2, events.Count);
        Assert.Equal("2025-01-31", events[0].ExDate);
        Assert.Equal("2025-02-14", events[0].PaymentDate);
        Assert.Equal(0.90, events[0].AmountPerShare!.Value, precision: 4);
        Assert.Equal("dividend", events[0].Kind);
        Assert.Equal("b3", events[0].Source);
        Assert.Equal("BRL", events[0].Currency);

        Assert.Equal("2025-02-28", events[1].ExDate);
        Assert.Equal(0.95, events[1].AmountPerShare!.Value, precision: 4);
    }

    [Fact]
    public void CompanyIncomeKeepsSourceLabelSeparateFromDividend()
    {
        const string json = """
        {"cashDividends":[
          {"typeStock":"ON","valueCash":"1,20","lastDatePriorEx":"15/03/2025","paymentDate":"30/03/2025","corporateAction":"DIVIDENDO"},
          {"typeStock":"ON","valueCash":"0,05","lastDatePriorEx":"15/03/2025","paymentDate":"30/03/2025","corporateAction":"RENDIMENTO"}
        ]}
        """;
        var items = B3OfficialMarketDataService.ParseCompanyDividendsJson("TEST3", json);
        Assert.Equal(2, items.Count);
        Assert.Single(items, x => x.Label == "Rendimento" && x.AmountPerShare == 0.05);
        Assert.Single(items, x => x.Label == "Dividendo" && x.AmountPerShare == 1.20);
    }

    [Fact]
    public void CompanySupplementSeparatesUnitsAndPreferredSharesByIsin()
    {
        const string json = """
            {"code":"KLBN","cashDividends":[
              {"isinCode":"BRKLBNACNPR9","rate":"0,12","lastDatePrior":"16/12/2025"},
              {"isinCode":"BRKLBNCDAM18","rate":"0,61","lastDatePrior":"16/12/2025"}]}
            """;
        Assert.Equal(0.12, Assert.Single(B3OfficialMarketDataService.ParseCompanyDividendsJson("KLBN4", json)).AmountPerShare);
        Assert.Equal(0.61, Assert.Single(B3OfficialMarketDataService.ParseCompanyDividendsJson("KLBN11", json)).AmountPerShare);
    }

    [Fact]
    public void ParseCompanyDividendsJson_FiltersShareClassAndDetectsJcp()
    {
        const string json = """
        [
          {
            "cashDividends": [
              { "typeStock": "ON", "valueCash": "1,20", "lastDatePriorEx": "15/03/2025", "paymentDate": "30/03/2025", "corporateAction": "DIVIDENDO" },
              { "typeStock": "PN", "valueCash": "1,35", "lastDatePriorEx": "15/03/2025", "paymentDate": "30/03/2025", "corporateAction": "DIVIDENDO" },
              { "typeStock": "PN", "valueCash": "0,85", "lastDatePriorEx": "20/06/2025", "paymentDate": "05/07/2025", "corporateAction": "JRS CAP PROPRIO" }
            ]
          }
        ]
        """;

        var petr4 = B3OfficialMarketDataService.ParseCompanyDividendsJson("PETR4", json);
        Assert.Equal(2, petr4.Count);
        Assert.Equal("dividend", petr4[0].Kind);
        Assert.Equal(1.35, petr4[0].AmountPerShare!.Value, precision: 4);
        Assert.Equal("jcp", petr4[1].Kind);
        Assert.Equal(0.85, petr4[1].AmountPerShare!.Value, precision: 4);

        var bbse3 = B3OfficialMarketDataService.ParseCompanyDividendsJson("BBSE3", json);
        var single = Assert.Single(bbse3);
        Assert.Equal("dividend", single.Kind);
        Assert.Equal(1.20, single.AmountPerShare!.Value, precision: 4);
    }

    [Fact]
    public void ParseCompanyDividendsJson_UnwrapsQuotedPayloadAndKeepsPetr4Installments()
    {
        const string inner = """
        [{"cashDividends":[
          {"isinCode":"BRPETRACNOR9","label":"JRS CAP PROPRIO","rate":"0,31311454000","lastDatePrior":"22/04/2026","paymentDate":"20/05/2026"},
          {"isinCode":"BRPETRACNPR6","label":"JRS CAP PROPRIO","rate":"0,31311454000","lastDatePrior":"22/04/2026","paymentDate":"20/05/2026"},
          {"isinCode":"BRPETRACNPR6","label":"JRS CAP PROPRIO","rate":"0,31311454000","lastDatePrior":"22/04/2026","paymentDate":"22/06/2026"},
          {"isinCode":"BRPETRACNPR6","label":"DIVIDENDO","rate":"1,21035949000","lastDatePrior":"07/12/2026","paymentDate":"23/12/2026"}
        ]}]
        """;
        var quoted = System.Text.Json.JsonSerializer.Serialize(inner);

        var events = B3OfficialMarketDataService.ParseCompanyDividendsJson("PETR4", quoted);

        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.Equal("b3", e.Source));
        Assert.Contains(events, e => e.Kind == "jcp" && e.PaymentDate == "2026-05-20");
        Assert.Contains(events, e => e.Kind == "jcp" && e.PaymentDate == "2026-06-22");
        Assert.Contains(events, e => e.Kind == "dividend" && e.PaymentDate == "2026-12-23" && e.ExDate == "2026-12-07");
        Assert.DoesNotContain(events, e => e.ExDate == "2026-04-22" && e.PaymentDate == "2026-05-20" && events.Count(x => x.PaymentDate == "2026-05-20") > 1);
    }

    [Fact]
    public void ParseFundDividendsJson_UnwrapsQuotedPayloadAndKeepsPaymentDate()
    {
        const string inner = """
        {"cashDividends":[{"rate":"0,84000000000","lastDatePrior":"29/05/2026","paymentDate":"15/06/2026","label":"RENDIMENTO"}]}
        """;
        var quoted = System.Text.Json.JsonSerializer.Serialize(inner);

        var events = B3OfficialMarketDataService.ParseFundDividendsJson("VISC11", quoted);

        var single = Assert.Single(events);
        Assert.Equal("2026-05-29", single.ExDate);
        Assert.Equal("2026-06-15", single.PaymentDate);
        Assert.Equal(0.84, single.AmountPerShare!.Value, precision: 4);
    }

    [Fact]
    public void ParseBcbMonthlyLastValueSeries_KeepsLatestDailyPtaxPerMonth()
    {
        const string json = """
        [
          { "data": "02/01/2025", "valor": "6.1920" },
          { "data": "31/01/2025", "valor": "5.8301" },
          { "data": "14/02/2025", "valor": "5.7412" },
          { "data": "28/02/2025", "valor": "5.8488" }
        ]
        """;

        var monthly = TreasuryPriceService.ParseBcbMonthlyLastValueSeries(json);

        Assert.Equal(2, monthly.Count);
        Assert.Equal(5.8301, monthly["2025-01"], precision: 4);
        Assert.Equal(5.8488, monthly["2025-02"], precision: 4);
    }

    [Fact]
    public void ParseCvmFiiStreams_ExtractsFiiDividendsFromIsinAndRendimentosDistribuir()
    {
        const string geralCsv = """
        Tipo_Fundo_Classe;CNPJ_Fundo_Classe;Data_Referencia;Versao;Data_Entrega;Nome_Fundo_Classe;Data_Funcionamento;Publico_Alvo;Codigo_ISIN
        Fundo;11.111.111/0001-11;2026-06-01;1;2026-07-10;CSHG RENDA URBANA;2018-04-17;GERAL;BRHGRUCTF008
        Fundo;22.222.222/0001-22;2026-06-01;1;2026-07-10;BTG LOGISTICA;2010-01-01;GERAL;BRBTLGCTF000
        """;
        const string compCsv = """
        CNPJ_Fundo_Classe;Data_Referencia;Cotas_Emitidas;Valor_Patrimonial_Cotas;Percentual_Dividend_Yield_Mes
        11.111.111/0001-11;2026-06-01;1000000;128.52;0.00738
        22.222.222/0001-22;2026-06-01;500000;107.04;0.00856
        """;
        const string apCsv = """
        CNPJ_Fundo_Classe;Data_Referencia;Rendimentos_Distribuir
        11.111.111/0001-11;2026-06-01;951000.00
        22.222.222/0001-22;2026-06-01;0
        """;

        using var g = new StringReader(geralCsv);
        using var c = new StringReader(compCsv);
        using var a = new StringReader(apCsv);
        var parsed = CvmFiiDividendsService.ParseCvmFiiStreams(g, c, a);

        Assert.Equal(2, parsed.Count);
        var hgru = Assert.Single(parsed["HGRU11"]);
        Assert.Equal("2026-06-30", hgru.ExDate);
        Assert.Equal("2026-07-15", hgru.PaymentDate);
        Assert.Equal(0.951, hgru.AmountPerShare!.Value, precision: 3);
        Assert.Equal("cvm", hgru.Source);

        var btlg = Assert.Single(parsed["BTLG11"]);
        Assert.Equal(0.9163, btlg.AmountPerShare!.Value, precision: 3);
    }
}
