using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record PriceObservation(string Symbol, DateOnly Day, double Price, string Method);
public sealed record ReturnPriceRelease(string Parent, DateOnly Through, PriceObservation[] Points)
{
    public static readonly string? Version = Environment.GetEnvironmentVariable("RETURN_PRICE_SHA256");
    private static readonly Lazy<Dictionary<(string,string),double>?> Index = new(() =>
        string.IsNullOrEmpty(Version) ? null : Load(Environment.GetEnvironmentVariable("DIVIDEND_ARCHIVE_DIR")
            ?? AppContext.BaseDirectory,Version,InstrumentRelease.Active is null ? throw new InvalidDataException()
            : InstrumentRelease.Version!));

    public static Dictionary<(string,string),double> Load(string folder,string version,string parent)
    {
        if (version.Length!=64 || !version.All(Uri.IsHexDigit)) throw new InvalidDataException();
        var bytes=File.ReadAllBytes(Path.Combine(folder,version+".json"));
        if (Convert.ToHexStringLower(SHA256.HashData(bytes))!=version) throw new InvalidDataException("Hash mismatch");
        var release=JsonSerializer.Deserialize<ReturnPriceRelease>(bytes,new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException();
        if (release.Parent!=parent || release.Points.Length==0) throw new InvalidDataException("Invalid price parent");
        var index=new Dictionary<(string,string),double>();
        foreach(var p in release.Points)
        {
            if (string.IsNullOrWhiteSpace(p.Symbol) || !double.IsFinite(p.Price) || p.Price<=0 ||
                p.Method is not ("daily" or "monthly" or "split_verified") || p.Day.Day<25 ||
                p.Day.AddDays(DateTime.DaysInMonth(p.Day.Year,p.Day.Month)-p.Day.Day)>release.Through ||
                !index.TryAdd((p.Symbol,p.Day.ToString("yyyy-MM",CultureInfo.InvariantCulture)),p.Price))
                throw new InvalidDataException("Invalid price observation");
        }
        return index;
    }
    public static ConsolidationMarketContext Attach(ConsolidationMarketContext context) =>
        context with { SupplementalUsdCloses=Index.Value, EstimatedMonths=MonthlyRelease.Active.Value,
            DailyBrlPrices=context.DailyBrlPrices ?? DailyPriceRelease.Active.Value };
}

public sealed record LiquidationBreakdown(decimal CashPerUnit, decimal AssetsPerUnit,
    decimal TotalPerUnit, decimal ReceiptFactor, decimal WholeUnits, decimal Fraction,
    decimal GrossCash, decimal GrossAssets, bool FiscalCostConfirmed, string Document)
{
    // FNET 1080455. The auction is separate from the cash amortization and from dividends.
    public decimal FractionUnitBrl => 67.9790661m;
    public DateOnly FractionPaymentDay => new(2026,1,14);
    public decimal EstimatedFractionBrl => decimal.Round(Fraction*FractionUnitBrl,2,MidpointRounding.AwayFromZero);
    public bool FractionCreditConfirmed => false;
    public string FractionDocument => "1080455";

    public static LiquidationBreakdown? From(IncomeEvidence item)
    {
        if (item.Isin!="BRIRDMCTF004" || item.Kind!="Amortizacao" ||
            item.Pay!=new DateOnly(2025,12,9) || item.Rate!=4.306051918m ||
            item.Quantity is not >0 || !item.Sources.Contains("1048878/1/0/2")) return null;
        // Financial statements, amortization table. Excludes individual taxes and fraction settlement.
        const decimal assets=73.78706886m, factor=0.884794245m;
        var n=item.Quantity.Value;
        var receipts=n*factor;
        return new(item.Rate,assets,decimal.Round(item.Rate+assets,8),factor,decimal.Floor(receipts),
            receipts-decimal.Floor(receipts),n*item.Rate,n*assets,false,"1247180");
    }
}

public sealed record MonthlyRelease(string Parent,DateOnly Through,CorroboratedMonth[] Months)
{
    public static readonly string? Version=Environment.GetEnvironmentVariable("RETURN_MONTH_SHA256");
    public static readonly Lazy<IReadOnlyDictionary<(string,string),CorroboratedMonth>?> Active=new(()=>
    {
        if (string.IsNullOrEmpty(Version)) return null;
        if (Version.Length!=64 || !Version.All(Uri.IsHexDigit)) throw new InvalidDataException();
        var file=Path.Combine(Environment.GetEnvironmentVariable("DIVIDEND_ARCHIVE_DIR") ?? AppContext.BaseDirectory,Version+".json");
        var bytes=File.ReadAllBytes(file);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes))!=Version) throw new InvalidDataException("Month hash");
        var release=JsonSerializer.Deserialize<MonthlyRelease>(bytes,new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException();
        var h=InstrumentRelease.Active ?? throw new InvalidDataException();
        if (release.Parent!=InstrumentRelease.Version || release.Through!=h.Through) throw new InvalidDataException("Month parent");
        var identity=h.Observations.ToLookup(o=>(o.Symbol,o.Day));
        foreach(var m in release.Months)
        {
            var first=DateOnly.ParseExact(m.Month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture);
            var closeDay=DateOnly.ParseExact(m.CloseDay,"yyyyMMdd",CultureInfo.InvariantCulture);
            if (m.Close<=0 || closeDay<first || closeDay>=first.AddMonths(1) || first.AddMonths(1).AddDays(-1)>release.Through || m.Events.Length==0 ||
                m.Events.DistinctBy(x=>x.Id).Count()!=m.Events.Length || h.Blocked.Contains(m.Isin+"/"+m.Month))
                throw new InvalidDataException("Invalid month");
            foreach(var e in m.Events)
            {
                var day=DateOnly.ParseExact(e.Record,"yyyy-MM-dd",CultureInfo.InvariantCulture);
                var pay=DateOnly.ParseExact(e.Pay,"yyyy-MM-dd",CultureInfo.InvariantCulture);
                var ids=identity[(m.Symbol,day)].SelectMany(o=>o.Identities).ToArray();
                if(ids.Length!=1 || ids[0][1]!=m.Isin || pay<day || pay<first || pay>=first.AddMonths(1) || e.Rate<=0)
                    throw new InvalidDataException("Invalid event");
            }
        }
        var index=release.Months.ToDictionary(x=>(x.Symbol,x.Month));
        if (EquityRelease.Active.Value is {} k)
            foreach (var m in k.Domestic) index.Add((m.Symbol,m.Month),m);
        return index;
    });
}
