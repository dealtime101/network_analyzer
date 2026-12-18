using System.Text.Json.Nodes;

namespace NetworkAnalyzer;

/// <summary>Continuous monitoring for the desktop window: while it is switched on (settings) and not paused, one-hour sessions are recorded back to back,
/// so the minutes before an unpredictable lag are already on disk when the shortcut marks it. Only these segments are ever deleted by themselves: the
/// oldest first, past a maximum age and a maximum total size. A segment that holds a marked lag (manual or automatic) is never deleted by this.</summary>
public sealed class ContinuousMonitor
{
    public const int SegmentMinutes = 60;
    readonly App app;
    int? mine;                  // id of the segment this monitor started and that may still be recording
    double holdUntil;           // a manual start asked the recorder: no new segment before this time
    volatile bool paused;
    public int PollMs { get; set; } = 5000;

    public ContinuousMonitor(App app) => this.app = app;

    public bool Paused => paused;
    /// <summary>True while a continuous segment is the running session.</summary>
    public bool Recording => app.Rec.Running && mine.HasValue && app.Rec.Sid == mine;

    public async Task SetPausedAsync(bool value)
    {
        paused = value;
        if (value && Recording) await app.StopSessionAsync();
    }

    /// <summary>Called before a session the user starts: a running segment is closed (it is kept, like any session) and no new one starts for a moment.</summary>
    public async Task YieldToManualAsync()
    {
        if (!Recording) return;
        holdUntil = Clock.Now() + 30;
        await app.StopSessionAsync();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(PollMs, ct); await TickAsync(); }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { Console.Error.WriteLine($"[continuous] {e.Message}"); }   // one bad turn must not end the monitoring
        }
    }

    public async Task TickAsync()
    {
        var cfg = app.Config.Load();
        if (!cfg.ContinuousEnabled || paused)
        {
            if (Recording) await app.StopSessionAsync();   // switched off or paused while a segment runs: it ends now
            return;
        }
        if (app.Rec.Running || Clock.Now() < holdUntil || app.Load is { State: "running" }) return;
        Purge(cfg.ContinuousKeepHours, cfg.ContinuousMaxMb);
        try
        {
            int sid = app.StartSession(new JsonObject { ["label"] = Loc.T("label.continuous"), ["minutes"] = SegmentMinutes });
            app.Rec.SetMeta(m => m.Continuous = true);
            mine = sid;
        }
        catch (ApiException e) when (e.Code == 409) { }   // the previous session is still closing: next turn
    }

    /// <summary>Deletes the finished continuous segments older than <paramref name="keepHours"/>, then the oldest ones while the segments together
    /// take more than <paramref name="maxMb"/>. Segments with a marked lag stay (they still count in the size). Returns how many were deleted.</summary>
    public int Purge(double keepHours, int maxMb)
    {
        int running = app.Rec.Running ? app.Rec.Sid ?? -1 : -1;
        var segs = app.Store.List().Where(h => h.Meta.Continuous && h.Ended != null && h.Id != running).OrderBy(h => h.Id).ToList();
        var kept = new Dictionary<int, bool>();
        bool Keep(SessionHeader h)
        {
            if (!kept.TryGetValue(h.Id, out var k))
            {
                var d = app.Store.Load(h.Id);
                kept[h.Id] = k = d is null || d.Marks.Any(m => m.Kind is "lag" or "auto_lag");   // unreadable: not ours to guess, it stays
            }
            return k;
        }
        int deleted = 0;
        void Remove(SessionHeader h)
        {
            try { app.Store.Delete(h.Id); app.Trends.Forget(h.Id); segs.Remove(h); deleted++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"[continuous] segment {h.Id} could not be deleted: {e.Message}"); }
        }
        double oldest = Clock.Now() - keepHours * 3600;
        foreach (var h in segs.Where(h => h.Ended < oldest).ToList()) if (!Keep(h)) Remove(h);
        long total = segs.Sum(h => app.Store.SizeOf(h.Id)), limit = (long)maxMb * 1024 * 1024;
        foreach (var h in segs.ToList())
        {
            if (total <= limit) break;
            if (Keep(h)) continue;
            long size = app.Store.SizeOf(h.Id);
            Remove(h);
            total -= size;
        }
        return deleted;
    }
}
