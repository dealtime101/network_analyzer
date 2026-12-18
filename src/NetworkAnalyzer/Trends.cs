namespace NetworkAnalyzer;

/// <summary>One target kind (gateway or Internet) over one local clock hour of one session.</summary>
public sealed record HourAgg(int Dow, int Hour, string Role, int N, int Lost, double? Median, double? P95);

public sealed class TrendCell
{
    public int Dow { get; set; }          // 0 = Sunday, as DateTime.DayOfWeek
    public int Hour { get; set; }         // local clock hour 0-23
    public TrendSide? Gw { get; set; }
    public TrendSide? Inet { get; set; }
}

public sealed class TrendSide
{
    public int N { get; set; }            // probes sent, all sessions and hours of the cell together
    public double LossPct { get; set; }
    public double? Median { get; set; }   // median of the hourly medians
    public double? P95 { get; set; }      // median of the hourly 95th percentiles
    public int Hours { get; set; }        // how many session-hours feed the cell
    public bool Enough { get; set; }      // false = too few probes to read: the page shows it as such, not as a good result
}

/// <summary>Trends over all the kept sessions: the day-of-week × hour grid answers "does my lag come back at the same hours, and does it touch the gateway or only the Internet?".
/// Each ended session is reduced once to hourly aggregates (kept in memory until it is deleted), so the grid never re-reads the journals.
/// Load-test phases are left out (the saturation is the cause there), and so are system pauses (no sample exists for them).</summary>
public sealed class Trends
{
    public const int MinProbes = 60;   // a cell below this many probes is "too few", not "fine"
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, List<HourAgg>> cache = new();

    public void Forget(int sessionId) => cache.TryRemove(sessionId, out _);

    public static List<HourAgg> Aggregate(SessionData d, TimeZoneInfo? tz = null)
    {
        tz ??= TimeZoneInfo.Local;
        var excl = d.Phases.Where(p => p.Name != "idle").Select(p => (A: p.T0, B: p.T1)).ToList();
        var res = new List<HourAgg>();
        foreach (var role in new[] { "gw", "inet" })
        {
            var samples = new List<Sample>();
            foreach (var tg in d.Targets)
                if ((role == "gw" && tg.Role == "gateway") || (role == "inet" && tg.Role is "internet" or "internet6"))
                    samples.AddRange(Stats.Outside(Diagnose.Usable(d.S($"ping:{tg.Id}")), excl));
            foreach (var g in samples.GroupBy(s => Local(s.T, tz)).OrderBy(g => g.Key))
            {
                var st = Stats.Rtt(g.ToList());
                if (st is null) continue;
                res.Add(new HourAgg((int)g.Key.DayOfWeek, g.Key.Hour, role, st.N, st.Lost, st.Median, st.P95));
            }
        }
        return res;
    }

    static DateTime Local(double t, TimeZoneInfo tz)
    {
        var l = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)), tz).DateTime;
        return new DateTime(l.Year, l.Month, l.Day, l.Hour, 0, 0);
    }

    /// <summary>The grid for the sessions of <paramref name="link"/> (empty = all). Only ended sessions count.</summary>
    public object Grid(SessionStore store, string? link)
    {
        var headers = store.List().Where(h => h.Ended != null).ToList();
        var links = headers.Select(h => h.Link).Where(l => !string.IsNullOrEmpty(l)).Distinct().OrderBy(l => l).ToList();
        var used = headers.Where(h => string.IsNullOrEmpty(link) || h.Link == link).ToList();
        var all = new List<HourAgg>();
        foreach (var h in used)
        {
            if (!cache.TryGetValue(h.Id, out var aggs))
            {
                var d = store.Load(h.Id);
                if (d is null) continue;
                cache[h.Id] = aggs = Aggregate(d);
            }
            all.AddRange(aggs);
        }
        var cells = new List<TrendCell>();
        foreach (var g in all.GroupBy(a => (a.Dow, a.Hour)).OrderBy(g => g.Key.Dow).ThenBy(g => g.Key.Hour))
            cells.Add(new TrendCell { Dow = g.Key.Dow, Hour = g.Key.Hour, Gw = Side(g, "gw"), Inet = Side(g, "inet") });
        return new { sessions = used.Count, links, min_n = MinProbes, cells };
    }

    static TrendSide? Side(IEnumerable<HourAgg> g, string role)
    {
        var l = g.Where(a => a.Role == role).ToList();
        if (l.Count == 0) return null;
        int n = l.Sum(a => a.N), lost = l.Sum(a => a.Lost);
        return new TrendSide
        {
            N = n, LossPct = n == 0 ? 0 : 100.0 * lost / n, Hours = l.Count, Enough = n >= MinProbes,
            Median = Stats.Median(l.Where(a => a.Median.HasValue).Select(a => a.Median!.Value)),
            P95 = Stats.Median(l.Where(a => a.P95.HasValue).Select(a => a.P95!.Value)),
        };
    }
}
