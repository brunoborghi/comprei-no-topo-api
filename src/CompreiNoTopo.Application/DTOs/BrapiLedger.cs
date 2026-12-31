namespace CompreiNoTopo.Application.DTOs;

public readonly record struct BrapiUseCount(int Quote, int History, int Events, int Profile, int Detail)
{
    public BrapiUseCount Add(BrapiUse use) => use switch
    {
        BrapiUse.Quote => this with { Quote = Quote + 1 },
        BrapiUse.History => this with { History = History + 1 },
        BrapiUse.Events => this with { Events = Events + 1 },
        BrapiUse.Profile => this with { Profile = Profile + 1 },
        _ => this with { Detail = Detail + 1 }
    };

    public BrapiUseCount Add(BrapiUseCount other) => new(Quote + other.Quote, History + other.History, Events + other.Events,
        Profile + other.Profile, Detail + other.Detail);

    public BrapiUsageByUse View() => new(Quote, History, Events, Profile, Detail);
}

/// What one process knows and has not stored yet: the refusals by UTC day and the last pause.
public sealed record BrapiPending(IReadOnlyDictionary<DateOnly, BrapiUseCount> Refused, DateTimeOffset? PausedFrom = null,
    DateTimeOffset? PausedUntil = null)
{
    public static readonly BrapiPending None = new(new Dictionary<DateOnly, BrapiUseCount>());

    public bool IsEmpty => Refused.Count == 0 && PausedUntil is null;

    public BrapiPending Add(BrapiPending other)
    {
        var refused = new Dictionary<DateOnly, BrapiUseCount>(Refused);
        foreach (var (day, count) in other.Refused) refused[day] = refused.GetValueOrDefault(day).Add(count);
        return new(refused, PausedFrom is { } from && !(other.PausedFrom < from) ? from : other.PausedFrom,
            PausedUntil is { } until && !(other.PausedUntil > until) ? until : other.PausedUntil);
    }
}

/// The stored count brought to today. Ended is the day that was over, to be kept, and null when the day is the same.
public sealed record BrapiLedger(BrapiSpend Current, BrapiSpend? Ended)
{
    public const int DaysKept = 90;

    /// Refusals of a day that another instance has already ended are left out.
    public static BrapiLedger Open(BrapiSpend? stored, DateOnly today, int daily, BrapiPending? pending = null, BrapiMonth? seen = null)
    {
        pending ??= BrapiPending.None;
        BrapiSpend? ended = null;
        var current = stored;
        if (stored is null || stored.Day < today)
        {
            if (stored is not null)
            {
                ended = With(stored, pending);
                if (seen is not null && seen.At < Start(today)) ended = ended with { Month = BrapiMonth.Latest(ended.Month, seen) };
            }
            var until = ended?.PausedUntil;
            current = new(today, 0, 0)
            {
                Month = ended?.Month,
                SentBy = default(BrapiUseCount),
                RefusedBy = default(BrapiUseCount),
                PausedSeconds = Seconds(today, Start(today), until),
                PausedUntil = until > Start(today) ? until : null
            };
        }
        current = With(current!, pending) with { Budget = daily };
        return new(current with { Month = BrapiMonth.Latest(current.Month, seen) }, ended);
    }

    /// One more request, or the refusal of it.
    public (bool Counted, BrapiSpend Next) Spend(bool quote, int daily, int quoteDaily, BrapiUse? use, DateTimeOffset now) =>
        BrapiSpend.Next(Current, Current.Day, quote, daily, quoteDaily, use, null, now) is { } next ? (true, next)
            : (false, Current with { RefusedBy = use is { } refused ? Current.RefusedBy?.Add(refused) : null });

    /// The day as it is kept and shown. A pause that goes on counts only up to now.
    public static BrapiUsageDay Day(BrapiSpend spend, DateTimeOffset now) => new(spend.Day.ToString("yyyy-MM-dd"), spend.SentBy?.View(),
        spend.RefusedBy?.View(), spend.Sent, spend.Budget,
        spend.PausedSeconds is { } paused ? (Math.Max(0, paused - Seconds(spend.Day, now, spend.PausedUntil)) + 59) / 60 : null,
        spend.Month?.Remaining, spend.Month?.Limit);

    // The pauses of the instances overlap: only what goes beyond the last one known is added.
    private static BrapiSpend With(BrapiSpend spend, BrapiPending pending)
    {
        var from = spend.PausedUntil > pending.PausedFrom ? spend.PausedUntil : pending.PausedFrom;
        return spend with
        {
            RefusedBy = pending.Refused.TryGetValue(spend.Day, out var refused) ? spend.RefusedBy?.Add(refused) : spend.RefusedBy,
            PausedSeconds = from is { } start ? spend.PausedSeconds + Seconds(spend.Day, start, pending.PausedUntil) : spend.PausedSeconds,
            PausedUntil = spend.PausedUntil is null || pending.PausedUntil > spend.PausedUntil ? pending.PausedUntil : spend.PausedUntil
        };
    }

    private static DateTimeOffset Start(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static int Seconds(DateOnly day, DateTimeOffset from, DateTimeOffset? until)
    {
        if (until is not { } to) return 0;
        var (start, end) = (Start(day), Start(day.AddDays(1)));
        return (int)Math.Max(0, Math.Ceiling(((to < end ? to : end) - (from > start ? from : start)).TotalSeconds));
    }
}

/// Without Today the count could not be read, and the days are not known.
public sealed record BrapiUsageHistory(IReadOnlyList<BrapiUsageDay> Days, BrapiUsageDay? Today, BrapiMonth? Month);
