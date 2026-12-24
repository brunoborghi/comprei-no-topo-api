using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record ExPayment(DateOnly Ex, DateOnly Pay, decimal Rate);
public sealed record ForeignMonth(string Symbol,string Month,ExPayment[] Events);
public sealed record GrossMonth(string Ticker,string Month,decimal GrossBrl,decimal ReturnPct);
public sealed record EquityRelease(string Parent, CorroboratedMonth[] Domestic, ForeignMonth[] Foreign)
{
    public static readonly string? Version=Environment.GetEnvironmentVariable("RETURN_EQUITY_SHA256");
    public static readonly Lazy<EquityRelease?> Active=new(() =>
    {
        if(string.IsNullOrEmpty(Version)) return null;
        if(Version.Length!=64 || !Version.All(Uri.IsHexDigit)) throw new InvalidDataException();
        var bytes=File.ReadAllBytes(Path.Combine(Environment.GetEnvironmentVariable("DIVIDEND_ARCHIVE_DIR")
            ?? AppContext.BaseDirectory,Version+".json"));
        if(Convert.ToHexStringLower(SHA256.HashData(bytes))!=Version) throw new InvalidDataException("Equity hash");
        var k=JsonSerializer.Deserialize<EquityRelease>(bytes,new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException();
        if(k.Parent!=MonthlyRelease.Version || k.Parent.Length!=64) throw new InvalidDataException("Equity parent");
        var end=InstrumentRelease.Active?.Through ?? throw new InvalidDataException();
        foreach(var m in k.Domestic)
        {
            var start=DateOnly.ParseExact(m.Month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture);
            var close=DateOnly.ParseExact(m.CloseDay,"yyyyMMdd",CultureInfo.InvariantCulture);
            if(m.Isin.Length!=12 || m.Close<=0 || close<start || close>=start.AddMonths(1) ||
                start.AddMonths(1).AddDays(-1)>end || m.Events.Length==0 ||
                m.Events.DistinctBy(e=>e.Id).Count()!=m.Events.Length ||
                m.Events.Any(e=>e.Kind is not ("Dividendo" or "JCP") || e.Rate<=0 ||
                    !e.Pay.StartsWith(m.Month+"-",StringComparison.Ordinal) ||
                    DateOnly.Parse(e.Record,CultureInfo.InvariantCulture)>DateOnly.Parse(e.Pay,CultureInfo.InvariantCulture)))
                throw new InvalidDataException("Equity distribution");
        }
        foreach(var m in k.Foreign)
        {
            var start=DateOnly.ParseExact(m.Month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture);
            if(start.AddMonths(1).AddDays(-1)>end || m.Events.Length==0 || m.Events.Distinct().Count()!=m.Events.Length ||
               m.Events.Any(e=>e.Ex>e.Pay || e.Rate<=0 || e.Pay<start || e.Pay>=start.AddMonths(1)))
                throw new InvalidDataException("Foreign distribution");
        }
        if(k.Foreign.DistinctBy(x=>(x.Symbol,x.Month)).Count()!=k.Foreign.Length) throw new InvalidDataException();
        return k;
    });

    // A standalone gross series must never replace net returns or feed a tax report.
    public List<GrossMonth> Estimate(IncomeEvidence[] evidence,ReturnReport? report,IReadOnlyDictionary<DateOnly,double> rates)
    {
        var results=new List<GrossMonth>();
        if(report==null)return results;
        var events=evidence.Where(e=>e.Currency=="USD").ToLookup(e=>(e.Ticker,e.Pay.ToString("yyyy-MM",CultureInfo.InvariantCulture)));
        var monthly=Foreign.ToDictionary(m=>(m.Symbol,m.Month));
        foreach(var series in report.Instruments)
        {
            var changed=new List<ReturnInput>();
            foreach(var p in series.Points)
            {
                var input=p.Input;
                var key=(series.Key,input.Month);
                var rows=events[key].ToArray();
                if(p.Gap=="income_coverage" && input.Income==null && input.Balance!=null &&
                    monthly.TryGetValue(key,out var proof) && rows.Length>0 &&
                    rows.All(x=>x.Status=="estimated" && x.EstimatedGross>0) &&
                    rows.Select(x=>(x.EligibilityDay,x.Pay,x.Rate)).Order()
                        .SequenceEqual(proof.Events.Select(x=>(x.Ex,x.Pay,x.Rate)).Order()))
                {
                    decimal? gross=0;
                    foreach(var row in rows) gross+=row.EstimatedGross*ObservedReturns.PtaxSale(row.Pay,rates)?.Rate;
                    if(gross>0)input=input with {Gap=null,Income=gross,Estimate="gross_usd"};
                }
                changed.Add(input);
            }
            if(!changed.Any(i=>i.Estimate=="gross_usd"))continue;
            foreach(var p in ObservedReturns.Link("instrument",series.Key,changed).Points)
                if(p.Input.Estimate=="gross_usd" && p.ReturnPct is decimal pct)
                    results.Add(new(series.Key,p.Input.Month,p.Input.Income!.Value,pct));
        }
        return results;
    }
}
