using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record InstrumentObservation(string Symbol, DateOnly Day, string[][] Identities);
public sealed record InstrumentChange(string Issuer, string[] Last, string[] First);
public sealed record IncomeParcel(string Id, string Hash, string Ticker, string Isin, string Issuer,
    string Kind, DateOnly Record, DateOnly Pay, decimal Rate);
public sealed record ArchiveDistribution(string Ticker, DateOnly Ex, DateOnly Pay, decimal Rate, string[] Sources);
public sealed record IncomeEvidence(string Ticker, string? Isin, string Kind, DateOnly EligibilityDay,
    DateOnly Pay, decimal Rate, string Currency, decimal? Quantity, decimal? EstimatedGross,
    string Status, string[] Sources);
public sealed record InstrumentRelease(string Parent, DateOnly Through, InstrumentObservation[] Observations,
    InstrumentChange[] Transitions, string[] Blocked, IncomeParcel[] Parcels, ArchiveDistribution[] Foreign)
{
    public static readonly string? Version = Environment.GetEnvironmentVariable("INSTRUMENT_ARCHIVE_SHA256");
    private static readonly Lazy<InstrumentRelease?> Current = new(() => string.IsNullOrEmpty(Version) ? null :
        Load(Environment.GetEnvironmentVariable("DIVIDEND_ARCHIVE_DIR") ?? AppContext.BaseDirectory,
            Version, DividendArchive.Version ?? throw new InvalidDataException("Missing parent")));
    public static InstrumentRelease? Active => Current.Value;

    public static InstrumentRelease Load(string directory, string version, string parent)
    {
        if (version.Length != 64 || !version.All(Uri.IsHexDigit)) throw new InvalidDataException();
        var bytes = File.ReadAllBytes(Path.Combine(directory, version + ".json"));
        if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(version,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Instrument release hash mismatch");
        var r = JsonSerializer.Deserialize<InstrumentRelease>(bytes,new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { NumberHandling = JsonNumberHandling.AllowReadingFromString }) ?? throw new InvalidDataException();
        if (r.Parent != parent || r.Through == default ||
            r.Observations.Any(x => x.Day > r.Through || x.Identities.Any(i=>i.Length!=2)) ||
            r.Transitions.Any(x=>x.Last.Length!=3 || x.First.Length!=3) ||
            r.Parcels.Any(x=>x.Record>x.Pay || x.Pay>r.Through || x.Rate<=0 || x.Isin.Length!=12 ||
                x.Kind is not ("Rendimento" or "Amortizacao") || x.Hash.Length!=64 || !x.Hash.All(Uri.IsHexDigit)) ||
            r.Parcels.DistinctBy(x=>x.Id).Count()!=r.Parcels.Length ||
            r.Foreign.Any(x=>x.Ex>x.Pay || x.Pay>r.Through || x.Rate<=0 || x.Sources.Length==0) ||
            r.Foreign.DistinctBy(x=>(x.Ticker,x.Ex,x.Pay)).Count()!=r.Foreign.Length)
            throw new InvalidDataException("Invalid instrument release");
        return r;
    }

    public IncomeEvidence[] Project(IEnumerable<PortfolioTransaction> transactions, DateOnly through)
    {
        var book=transactions.ToLookup(t=>t.Ticker,StringComparer.OrdinalIgnoreCase);
        var conversions=book.SelectMany(g=>g).Where(t=>t.Group=="Conversão").ToLookup(t=>t.Date);
        var output=new List<IncomeEvidence>();
        void Add(string symbol,string? isin,string kind,DateOnly day,DateOnly pay,decimal rate,string currency,
            string[] sources,bool identity)
        {
            if (pay>through || !book.Contains(symbol)) return;
            decimal quantity=0;
            var status=identity ? "estimated" : "identity_review";
            foreach(var row in book[symbol].OrderBy(t=>t.Date,StringComparer.Ordinal))
            {
                var trade=DateOnly.ParseExact(row.Date,"yyyy-MM-dd",CultureInfo.InvariantCulture);
                if (trade>day || currency=="USD" && trade==day) break;
                // The explicit incoming units determine eligibility only, never transferred cost.
                var pair=conversions[row.Date].ToArray();
                var paired=currency=="BRL" && row.Group=="Conversão" && pair.Length==2 &&
                    pair.All(t=>t.Currency==currency && t.Status=="Confirmado" && t.Quantity>0) &&
                    pair.Any(t=>t.Ticker!=symbol && t.Type==(row.Type=="Compra" ? "Venda" : "Compra"));
                if (currency=="BRL" && row.Type=="Desdobramento" && row.EventFactor is >0 &&
                    row.Currency==currency && row.Status=="Confirmado")
                {
                    quantity*=(decimal)row.EventFactor.Value;
                    continue;
                }
                if ((!paired && row.Group!="Negociação") || row.Type is not ("Compra" or "Venda") ||
                    row.Currency!=currency || row.Quantity is not >0 || row.Status!="Confirmado")
                { status="position_review"; break; }
                quantity+=(row.Type=="Compra" ? 1 : -1)*(decimal)row.Quantity.Value;
                if (quantity<0) { status="position_review"; break; }
            }
            if (status=="estimated" && quantity==0) return;
            if (kind=="Amortizacao" && status=="estimated") status="principal_review";
            output.Add(new(symbol,isin,kind,day,pay,rate,currency,status is "estimated" or "principal_review"?quantity:null,
                status=="estimated"?quantity*rate:null,status,sources));
        }
        var index=Observations.ToLookup(o=>(o.Symbol,o.Day));
        foreach(var p in Parcels)
        {
            var ids=index[(p.Ticker,p.Record)].SelectMany(x=>x.Identities).ToArray();
            Add(p.Ticker,p.Isin,p.Kind,p.Record,p.Pay,p.Rate,"BRL",[p.Id,p.Hash],
                ids.Length==1 && ids[0][0]==p.Issuer && ids[0][1]==p.Isin);
        }
        foreach(var f in Foreign)
            Add(f.Ticker,null,"distribution",f.Ex,f.Pay,f.Rate,"USD",f.Sources,true);
        return output.ToArray();
    }
}

public sealed record IncomeContribution(string Ticker, DateOnly Pay, DateOnly? FxDay, decimal? FxRate,
    decimal? GrossBrl, decimal? PercentagePoints, string? BasisGap)
{
    // Standalone gross component only. Never add it to a return already including income.
    public static IncomeContribution[] Calculate(IncomeEvidence[] rows,
        CompreiNoTopo.Domain.Services.ReturnReport? report, IReadOnlyDictionary<DateOnly,double> rates)
    {
        var result = new List<IncomeContribution>();
        foreach (var row in rows.Where(r=>r.Status=="estimated" && r.EstimatedGross>0))
        {
            var fx = CompreiNoTopo.Domain.Services.ObservedReturns.PtaxSale(row.Pay,rates);
            var gross = row.Currency=="BRL" ? row.EstimatedGross :
                row.Currency=="USD" ? row.EstimatedGross * fx?.Rate : null;
            var points = report?.Instruments.Find(s=>s.Key==row.Ticker)?.Points;
            var month = row.Pay.ToString("yyyy-MM",CultureInfo.InvariantCulture);
            var i = points?.FindIndex(p=>p.Input.Month==month) ?? -1;
            decimal? basis = null;
            if (i>0 && points![i-1].Input.Month==row.Pay.AddMonths(-1).ToString("yyyy-MM",CultureInfo.InvariantCulture)
                && points[i].Gap=="income_coverage" && points[i].Input.Income==null)
                basis=points[i-1].Input.Balance+points[i].Input.WeightedFlow;
            result.Add(new(row.Ticker,row.Pay,row.Currency=="USD"?fx?.Day:null,row.Currency=="USD"?fx?.Rate:null,
                gross,basis>0 ? 100m*gross/basis : null,
                gross==null ? "missing_fx" : basis>0 ? null : i<0 ? "no_monthly_position" :
                points![i].Gap is "conversion_basis" or "missing_close" ? points[i].Gap :
                basis<=0 ? "nonpositive_base" : "unavailable_basis"));
        }
        return result.ToArray();
    }
}
