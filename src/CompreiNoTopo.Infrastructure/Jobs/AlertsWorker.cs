using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Analytics;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Infrastructure.Caching;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Grpc.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Jobs;

/// The price and income alerts. Prices while the market of the asset is open, on a day with a session of B3; incomes while B3 is
/// closed. The reservation is in the database of the API and the alerts are in the one of the app, so what keeps a notice from
/// repeating is the transaction of the store, and not the reservation.
public sealed class AlertsWorker(NamedAlertStore store, JobReservations jobs, ILiveQuoteProvider quotes, ITradingCalendar calendar, IMarketSessions sessions,
    ISharedMarketRepository shared, IConsolidatedMarketReader fundamentals, IListedFundKindReader kinds, IPushSender push, IStreetModeReader street, IMemoryCache cache,
    TimeProvider clock, ILogger<AlertsWorker> logger, IProductEvents? events = null) : IAlertsEvaluator
{
    /// Nobody asks again for a window of five minutes that has passed. The receipt stays only to be looked at.
    private static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    private const int WindowSeconds = 300, MaxTickers = 500, RecentDays = 30;

    /// The devices and the street mode are read once for each owner.
    private sealed class Tally(bool rehearsal, List<ProductEvent> told)
    {
        /// One event for each notice that was saved. They go out after the reservation, which a slow service would otherwise outlast.
        public List<ProductEvent> Told => told;
        public bool Rehearsal => rehearsal;
        public int Fired, Pushed, Failed;
        /// Whose devices could not be read: that is not an owner without one.
        public readonly HashSet<string> Unread = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<PushDevice>> Devices = new(StringComparer.Ordinal);
        public readonly Dictionary<string, bool> Street = new(StringComparer.Ordinal);
    }

    public async Task<SourceReading<AlertsEvaluation>> EvaluateAsync(CancellationToken ct)
    {
        var round = new JobRound(ServerJob.AlertsEvaluate, jobs, events);
        var told = new List<ProductEvent>();
        try { return await round.RunAsync(() => ReserveAsync(round, told, ct)); }
        finally { await round.TellAsync(told); }
    }

    private Task<AlertsEvaluation> ReserveAsync(JobRound round, List<ProductEvent> told, CancellationToken ct) =>
        jobs.RunAsync("alerts", (clock.GetUtcNow().ToUnixTimeSeconds() / WindowSeconds).ToString(CultureInfo.InvariantCulture), TimeSpan.FromSeconds(240),
            async (lease, token) =>
            {
                var evaluation = await RunAsync(lease.Rehearsal, told, token);
                if (evaluation.Failed > 0) round.Incomplete();
                return evaluation;
            }, _ => true, ct, Kept);

    private async Task<AlertsEvaluation> RunAsync(bool rehearsal, List<ProductEvent> told, CancellationToken ct)
    {
        var today = TradingSessions.DayOf(clock.GetUtcNow());
        // Asked for and waited: the state of the markets may still not know the holidays when the process has just started.
        var session = (await calendar.ReadAsync(today, ct)).On(today) != null;
        var markets = sessions.Read();
        bool Open(Market.Market market) => session && (markets is null || market switch
        {
            Market.Market.B3 => markets.B3.Open,
            Market.Market.Us => markets.Us.Open,
            Market.Market.Fx => markets.Fx.Open,
            _ => markets.Crypto.Open
        });

        var tally = new Tally(rehearsal, told);
        var considered = new List<ActiveAlert>();
        foreach (var owner in (await ActiveAsync(ct)).GroupBy(a => a.Owner, StringComparer.Ordinal))
        {
            considered.AddRange(owner.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).Take(AlertRules.MaxActive));
            if (!rehearsal && owner.Skip(AlertRules.MaxActive).Any()) await store.TellLimitAsync(owner.Key, clock.GetUtcNow(), ct);
        }
        var priced = considered.Where(a => AlertRules.OnPrice(a.Rule) && Open(MarketSessions.MarketOf(a.Ticker))).ToList();
        var incomes = Open(Market.Market.B3) ? [] : considered.Where(a => a.Rule == AlertRules.Income).ToList();

        await PricesAsync(priced, tally, ct);
        await IncomesAsync(incomes, today, tally, ct);
        if (!rehearsal) foreach (var owner in tally.Devices.Keys) await store.TrimAsync(owner, ct);
        var evaluated = priced.Count + incomes.Count;
        var reason = evaluated > 0 ? null : AlertsEvaluation.Nothing(considered.Count, considered.Any(a => AlertRules.OnPrice(a.Rule)), session);
        logger.LogInformation("Alertas avaliados. Considerados {Considered}, avaliados {Evaluated}, disparados {Fired}, enviados {Pushed}, falhas {Failed}, motivo {Reason}",
            considered.Count, evaluated, tally.Fired, tally.Pushed, tally.Failed, reason ?? "-");
        return new(evaluated, tally.Fired, tally.Pushed, tally.Failed) { Considered = considered.Count, Reason = reason };
    }

    /// The database of the app has no index of the group and may refuse the query. Its message says what to create, and names no owner.
    private async Task<IReadOnlyList<ActiveAlert>> ActiveAsync(CancellationToken ct)
    {
        try { return await store.ActiveAsync(ct); }
        catch (RpcException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError("Consulta dos alertas ativos recusada. {Status} {Detail}", ex.StatusCode, ex.Status.Detail);
            throw;
        }
    }

    private static string Symbol(ActiveAlert alert) => alert.Ticker.Trim().ToUpperInvariant();

    private async Task PricesAsync(IReadOnlyList<ActiveAlert> alerts, Tally tally, CancellationToken ct)
    {
        if (alerts.Count == 0) return;
        var symbols = alerts.OrderBy(a => a.CreatedAt).Select(Symbol).Distinct(StringComparer.Ordinal).ToArray();
        if (symbols.Length > MaxTickers) logger.LogWarning("Ativos de alertas acima do limite. {Count}", symbols.Length);
        var prices = await quotes.GetQuotesAsync([.. symbols.Take(MaxTickers)], ct);
        foreach (var alert in alerts)
        {
            if (!prices.TryGetValue(Symbol(alert), out var quote) || quote.Clock is not { Operational: true, TradedAt: { } text } ||
                !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var traded)) continue;
            var (day, repeats) = (TradingSessions.DayOf(traded), AlertRules.OncePerSession(alert.Rule));
            if (repeats && alert.LastFiredAt is { } before && TradingSessions.DayOf(before) >= day) continue;
            var book = alert.Rule == "pvp_below" ? await BookAsync(Symbol(alert), ct) : null;
            if (AlertRules.Fired(alert.Rule, alert.Target, quote.Price, quote.ChangePct, book) is not { } value) continue;
            // An alert that rests is told once each time its owner arms it, even twice on a day.
            var id = NamedAlertStore.NoticeId(alert, repeats ? day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : alert.ArmedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            await FireAsync(alert, [new(id, AlertRules.Title(alert.Rule, alert.Ticker, alert.Target, quote.Currency),
                AlertRules.Body(alert.Rule, value, quote.Price, quote.Currency, traded, MarketSessions.MarketOf(alert.Ticker) == Market.Market.B3),
                quote.Price, traded)], value, !repeats, null, tally, ct);
        }
    }

    /// The book value of a share, which changes once a month at most. Absent is remembered too.
    private async Task<double?> BookAsync(string symbol, CancellationToken ct)
    {
        var ticker = BrapiSymbols.Canonical(symbol);
        var key = "alerts:book:" + ticker;
        return cache.TryGetValue(key, out double? kept) ? kept
            : cache.Store(key, (await fundamentals.ReadAsync(ticker, null, ct))?.Data.Vpa, TimeSpan.FromHours(1));
    }

    private async Task IncomesAsync(IReadOnlyList<ActiveAlert> alerts, DateOnly today, Tally tally, CancellationToken ct)
    {
        var recent = new Dictionary<string, List<(ServerCorporateEvent Event, DateOnly Day)>>(StringComparer.Ordinal);
        foreach (var ticker in alerts.OrderBy(a => a.CreatedAt).Select(a => BrapiSymbols.Canonical(a.Ticker)).Distinct(StringComparer.Ordinal).Take(MaxTickers))
            recent[ticker] = [.. ((await shared.GetCorporateEventsCacheDocumentAsync(ticker, ct))?.Events ?? [])
                .Where(e => e.Kind is "dividend" or "jcp" or "amortization" && e.AmountPerShare is > 0 && e.Announcement is { } told &&
                    told <= today && told >= today.AddDays(-RecentDays) && Date(e.ExDate) != null)
                .Select(e => (e, Date(e.ExDate)!.Value)).OrderBy(e => e.e.Announcement).ThenBy(e => e.e.Id, StringComparer.Ordinal)];

        List<(ServerCorporateEvent Event, DateOnly Day)> Announced(ActiveAlert alert) =>
            [.. recent.GetValueOrDefault(BrapiSymbols.Canonical(alert.Ticker), []).Where(e => e.Event.Announcement >= TradingSessions.DayOf(alert.ArmedAt))];
        var due = alerts.Where(a => Announced(a).Count > 0).ToList();
        if (due.Count == 0) return;
        var receipts = await store.ReceiptsAsync(due, ct);
        foreach (var alert in due)
        {
            var (told, notices, amount) = (receipts[alert].ToList(), new List<AlertNotice>(), 0d);
            foreach (var (income, day) in Announced(alert))
            {
                var paid = income.AmountPerShare!.Value;
                if (AlertRules.Known(told, income.Kind, day, paid)) continue;
                var eventKey = AlertRules.IncomeKey(income.Kind, day, paid);
                told.Add(eventKey);
                var fund = await FundAsync(BrapiSymbols.Canonical(alert.Ticker), ct);
                amount = paid;
                notices.Add(new(NamedAlertStore.NoticeId(alert, JobLease.Digest(eventKey)[..16]), AlertRules.IncomeTitle(alert.Ticker, income.Kind, fund),
                    AlertRules.IncomeBody(alert.Ticker, income.Kind, fund, paid, income.Currency, income.Announcement!.Value, Date(income.PaymentDate),
                        income.Marks?.Contains(EventMarks.PaymentDateDeadline) == true), null, null));
            }
            if (notices.Count > 0) await FireAsync(alert, notices, amount, false, told, tally, ct);
        }
    }

    private static DateOnly? Date(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private async Task<bool> FundAsync(string ticker, CancellationToken ct) => await kinds.ReadKindAsync(ticker, ct) is { } kind
        ? kind is "fii" or "etf" or "fi-infra" or "fi-agro" or "fip" or "fidc" : CorporateDividendCanonicalizer.LooksLikeListedFiiTicker(ticker);

    /// One alert that cannot be written does not stop the others. It stays as it was, for the next run.
    private async Task FireAsync(ActiveAlert alert, IReadOnlyList<AlertNotice> notices, double value, bool rests, IReadOnlyList<string>? told, Tally tally, CancellationToken ct)
    {
        try
        {
            if (!tally.Rehearsal && !await store.FireAsync(alert, notices, value, rests, told, clock.GetUtcNow(), ct)) return;
            tally.Fired += notices.Count;
            if (tally.Rehearsal) return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            tally.Failed++;
            logger.LogWarning("Alerta não gravado. {Kind}", ex.GetType().Name);
            return;
        }
        var sending = 0;
        var results = new List<NoticeDelivery>();
        try
        {
            if (!tally.Devices.TryGetValue(alert.Owner, out var devices))
            {
                tally.Devices[alert.Owner] = [];
                tally.Unread.Add(alert.Owner);
                tally.Devices[alert.Owner] = devices = [.. await store.DevicesAsync(alert.Owner, ct)];
                tally.Unread.Remove(alert.Owner);
            }
            foreach (var notice in notices)
            {
                string[] tokens = [.. devices.Select(d => d.Token).Distinct(StringComparer.Ordinal)];
                if (tokens.Length == 0)
                {
                    if (!tally.Unread.Contains(alert.Owner)) results.AddRange(Enumerable.Repeat(NoticeDelivery.NoDevice, notices.Count - results.Count));
                    return;
                }
                sending = tokens.Length;
                // In doubt the text is the discreet one.
                if (!tally.Street.TryGetValue(alert.Owner, out var hidden))
                    tally.Street[alert.Owner] = hidden = await street.IsOnAsync(alert.Owner, ct) ?? true;
                var (title, body) = hidden ? AlertRules.Discreet(alert.Rule) : (notice.Title, notice.Body);
                var result = await push.SendAsync(new(title, body, alert.Id, hidden ? null : alert.Ticker, notice.Id), tokens, ct);
                results.Add(result.Sent > 0 ? NoticeDelivery.Sent : NoticeDelivery.Refused);
                tally.Pushed += result.Sent;
                tally.Failed += tokens.Length - result.Sent - result.InvalidTokens.Count;
                sending = 0;
                foreach (var gone in devices.Where(d => result.InvalidTokens.Contains(d.Token)).ToList())
                {
                    devices.Remove(gone);
                    await store.ForgetAsync(gone, ct);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The notice is already saved.
            tally.Failed += Math.Max(1, sending);
            logger.LogWarning("Envio do aviso interrompido. {Kind}", ex.GetType().Name);
        }
        finally
        {
            // Every notice here is saved. What was interrupted reached no device.
            var kind = alert.Rule == AlertRules.Income ? NoticeKind.Income : NoticeKind.Price;
            for (var i = 0; i < notices.Count; i++)
                if (ProductEvents.NoticeSent(alert.Owner, kind, alert.Ticker, i < results.Count ? results[i] : NoticeDelivery.Refused) is { } sent) tally.Told.Add(sent);
        }
    }
}
