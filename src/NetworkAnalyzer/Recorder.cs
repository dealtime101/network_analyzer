using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace NetworkAnalyzer;

public static class Clock
{
    /// <summary>Unix time in seconds (wall clock: it keeps running during a system sleep, which is how pauses are detected).</summary>
    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

public sealed class TargetState
{
    public string Mode { get; set; } = "icmp";
    public int? Port { get; set; }
    public bool NoResponse { get; set; }
}

public sealed class LiveTarget
{
    public string Label { get; set; } = "";
    public string Role { get; set; } = "";
    public string Host { get; set; } = "";
    public string Mode { get; set; } = "icmp";
    public int? Port { get; set; }
    public bool NoResponse { get; set; }
    public RttStats? Stats { get; set; }
}

public sealed class RecorderStatus
{
    public bool Running { get; set; }
    public int? Sid { get; set; }
    public double Started { get; set; }
    public int PlannedS { get; set; }
    public double RemainingS { get; set; }
    public List<string> Notes { get; set; } = new();
    public string? Phase { get; set; }
    public List<Mark> Marks { get; set; } = new();
    public List<Phase> Phases { get; set; } = new();
}

/// <summary>
/// One monitoring session = several measurement tasks running at the same time + one writer.
/// Traffic generated in normal monitoring: ~1 ping/s per target (≈ 100 bytes) + 1 DNS query / 5 s
/// + every 15 s two "cold" queries (the system resolver and the 1.1.1.1 reference) = a few KB/s.
/// </summary>
public sealed class Recorder : IDisposable
{
    public const double Interval = 1.0;
    public const double GapS = 8.0;      // abnormal delay between two measurements = sleep / freeze of the system
    const int LiveMax = 7200;
    /// <summary>The display name of a target is derived from its id and host (Target.Label), not stored here.</summary>
    public static readonly (string Id, string Host)[] InternetTargets = { ("cloudflare", "1.1.1.1"), ("google", "8.8.8.8"), ("quad9", "9.9.9.9") };
    static readonly string[] HitNames = { "www.wikipedia.org", "www.microsoft.com", "www.cloudflare.com", "www.mozilla.org" };
    static readonly string[] WriteFailedNote = { "write_failed" };
    static readonly string[] SamplesDroppedNote = { "samples_dropped" };

    readonly SessionStore store;
    readonly object gate = new();
    readonly Dictionary<string, List<Sample>> live = new();
    long liveSeq;   // last insertion number handed out (under gate); never reset, so a cursor from an earlier session only ever returns too much
    readonly Dictionary<string, TargetState> targetState = new();
    readonly List<string> notes = new();
    readonly List<Phase> phases = new();
    readonly List<Mark> marks = new();
    CancellationTokenSource? cts;
    List<Task> tasks = new();
    SessionWriter? writer;
    SessionHeader? header;
    (string Name, double T0, PhaseMeta Meta)? curPhase;
    double lastGap;
    TaskCompletionSource? stopDone;   // completed when the latest StopAsync has closed its session
    bool stopping;   // StopAsync is closing the previous session: Start must wait
    int epoch;       // incremented by every Start: what a loop emits while closing is only kept if its session is still the current one
    readonly List<Task> traceTasks = new();

    public Recorder(SessionStore store) => this.store = store;

    // Defaults are the real thing; tests replace them (no Wi-Fi hardware, short delays).
    public double GapThresholdS { get; set; } = GapS;
    public int WifiPollMs { get; set; } = 5000;
    public int TrafficPollMs { get; set; } = 1000;
    public Func<string?, (string Name, long Rx, long Tx)?> CounterReader { get; set; } = ReadCounters;
    public Func<Task<WifiInfo?>> WifiReader { get; set; } = SysInfo.ReadWifiAsync;
    /// <summary>Test seam: one ICMP probe of an address.</summary>
    public Func<IPAddress, int, Task<ProbeResult>> Pinger { get; set; } = Probes.PingAsync;
    public Func<int?, string?, Task<WifiNeighbors?>> NeighborReader { get; set; } = SysInfo.ReadNeighborsAsync;

    public bool Running { get; private set; }
    public int? Sid { get; private set; }
    public double Started { get; private set; }
    public int PlannedS { get; private set; }
    public List<Target> Targets { get; private set; } = new();
    public EnvInfo Env { get; private set; } = new();

    // ------------------------------------------------------------------ targets
    public static Target? ParseCustom(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        string host = text;
        int port = 443;
        if (text.StartsWith('['))  // [ipv6] or [ipv6]:port
        {
            int close = text.IndexOf(']');
            if (close < 0) throw new ArgumentException(Loc.T("err.invalid_host", text));
            host = text[1..close];
            var rest = text[(close + 1)..];
            if (rest.Length > 0 && (rest[0] != ':' || !int.TryParse(rest[1..], out port) || port is < 1 or > 65535))
                throw new ArgumentException(Loc.T("err.invalid_port", rest.TrimStart(':')));
        }
        else if (text.Count(c => c == ':') == 1)
        {
            var parts = text.Split(':');
            host = parts[0];
            if (!int.TryParse(parts[1], out port) || port is < 1 or > 65535) throw new ArgumentException(Loc.T("err.invalid_port", parts[1]));
        }
        Probes.ValidateHost(host);
        return new Target { Id = "custom", Host = host, Role = "custom", Family = 0, TcpPort = port };
    }

    public static List<Target> BuildTargets(EnvInfo env, string? custom = "", string? gatewayOverride = "")
    {
        var a = env.Active;
        var t = new List<Target>();
        var gw = string.IsNullOrWhiteSpace(gatewayOverride) ? a?.Gw4 : gatewayOverride;
        // an IPv6 address typed as the gateway is family 6 like the detected one (family 4 would fail to resolve on every try), with the zone a link-local address needs
        string WithScope(string h) => a is { Index: > 0 } && h.StartsWith("fe80", StringComparison.OrdinalIgnoreCase) && !h.Contains('%') ? $"{h}%{a.Index}" : h;
        if (!string.IsNullOrEmpty(gw))
        {
            var host = Probes.ValidateHost(gw);
            bool v6 = IPAddress.TryParse(host.Split('%')[0], out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            t.Add(new Target { Id = "gateway", Host = v6 ? WithScope(host) : host, Role = "gateway", Family = v6 ? 6 : 4 });
        }
        else if (a?.Gw6 != null)
            t.Add(new Target { Id = "gateway", Host = WithScope(a.Gw6), Role = "gateway", Family = 6 });
        foreach (var (id, host) in InternetTargets)
            t.Add(new Target { Id = id, Host = host, Role = "internet", Family = 4, TcpPort = 443 });
        if (env.Ipv6Global)
            t.Add(new Target { Id = "cloudflare6", Host = "2606:4700:4700::1111", Role = "internet6", Family = 6, TcpPort = 443 });
        var c = ParseCustom(custom);
        if (c != null) t.Add(c);
        return t;
    }

    // ------------------------------------------------------------------ writing
    /// <summary>`ct` is the token of the task that measured: once its session is stopped it is cancelled, and a
    /// measurement that finishes late is dropped instead of landing in a closed writer or in the next session.</summary>
    public void Emit(string series, double? value, bool ok, string info = "", double? t = null, CancellationToken ct = default)
    {
        var tt = t ?? Clock.Now();
        if (value is { } x && !double.IsFinite(x)) { value = null; ok = false; info = "invalid_value"; }  // e.g. a rate computed over a zero interval: not a measurement
        SessionWriter? w;
        lock (gate)
        {
            if (ct.IsCancellationRequested) return;
            if (!live.TryGetValue(series, out var l)) live[series] = l = new List<Sample>();
            l.Add(new Sample(tt, value, ok, info, ++liveSeq));
            if (l.Count > LiveMax) l.RemoveRange(0, l.Count - LiveMax);
            w = writer;
        }
        w?.Sample(tt, series, value, ok, info);
    }

    public void MarkNow(string kind, string note = "", double? t = null, CancellationToken ct = default)
    {
        var tt = t ?? Clock.Now();
        SessionWriter? w;
        lock (gate)
        {
            if (ct.IsCancellationRequested) return;
            if (kind == "gap")  // several tasks notice the same sleep; each reports its own last sample, up to ~5 s apart, in any order
            {
                if (Math.Abs(tt - lastGap) < 6) return;
                lastGap = tt;
            }
            marks.Add(new Mark { T = tt, Kind = kind, Note = note });
            w = writer;
        }
        w?.Mark(tt, kind, note);
    }

    /// <param name="sessionEpoch">When given, the change only applies if that session is still the running one (a slow scan must not write into the next header).</param>
    public void SetMeta(Action<SessionMeta> change, int? sessionEpoch = null)
    {
        lock (gate)
        {
            if (header is null) return;
            if (sessionEpoch.HasValue && (epoch != sessionEpoch.Value || !Running)) return;
            change(header.Meta);
            store.SaveHeader(header);
        }
    }

    void AddNote(string n) { lock (gate) if (!notes.Contains(n)) notes.Add(n); }

    /// <summary>Runs a measuring loop; an unexpected exception is written to stderr and flagged in the session's notes at once (not only at the stop),
    /// then the loop is started again after a pause: one bad moment must not leave hours without that measurement.</summary>
    async Task Supervise(string name, Func<Task> loop, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await loop(); return; }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[recorder] measurement '{name}' crashed and is restarted: {e}");
                AddNote("task_failed");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    // ------------------------------------------------------------------ life cycle
    public int Start(EnvInfo env, List<Target> targets, double minutes, string label = "", string link = "auto", ConfigSnapshot? snap = null)
    {
        lock (gate)
        {
            if (Running) throw new InvalidOperationException(Loc.T("err.running"));
            if (stopping) throw new InvalidOperationException(Loc.T("err.stopping"));
            if (link == "auto") link = env.Active?.Kind ?? "unknown";
            Started = Clock.Now();
            PlannedS = (int)(minutes * 60);
            header = new SessionHeader
            {
                Started = Started, Label = label, Link = link, PlannedS = PlannedS,
                Meta = new SessionMeta { Env = env, Targets = targets, IntervalS = Interval, CfgSnapshot = snap },
            };
            Sid = store.Create(header);
            writer = store.OpenWriter(Sid.Value);
            Env = env;
            Targets = targets;
            live.Clear(); notes.Clear(); targetState.Clear(); phases.Clear(); marks.Clear(); curPhase = null; lastGap = 0;
            epoch++;
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            tasks = new List<Task>();
            Running = true;
            var a = env.Active;
            foreach (var tg in targets) tasks.Add(Task.Run(() => Supervise("ping " + tg.Id, () => PingLoop(tg, ct), ct)));
            if (a?.Dns.Count > 0) tasks.Add(Task.Run(() => Supervise("dns", () => DnsLoop(a.Dns[0], ct), ct)));
            else notes.Add("no_dns");
            tasks.Add(Task.Run(() => Supervise("traffic", () => TrafficLoop(a?.Name, ct), ct)));
            if (a?.Kind == "wifi") tasks.Add(Task.Run(() => Supervise("wifi", () => WifiLoop(ct), ct)));
            else notes.Add("not_wifi");
            tasks.Add(Task.Run(() => Supervise("auto-trace", () => AutoTraceLoop(ct), ct)));
            tasks.Add(Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(PlannedS), ct); } catch (OperationCanceledException) { return; }
                _ = Task.Run(StopAsync);
            }));
            return Sid.Value;
        }
    }

    public async Task StopAsync()
    {
        Task[] pending = [], traces = [];
        CancellationTokenSource? c = null;
        SessionHeader? hdr = null;
        SessionWriter? wr = null;
        Task? inFlight = null;
        TaskCompletionSource? mine = null;
        lock (gate)
        {
            if (!Running) inFlight = stopDone?.Task;   // a stop is already closing the session: the caller waits for it too
            else
            {
            mine = stopDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Running = false;
            stopping = true;     // no Start until this stop has finished: it still has the session's header and writer to close
            hdr = header; wr = writer;   // this session's own, not whatever the fields hold later
            c = cts;
            pending = tasks.ToArray();
            traces = traceTasks.ToArray();  // Running is false now: TraceAsync adds no more
            traceTasks.Clear();             // the next session must not wait for this one's traces
            }
        }
        if (mine is null) { if (inFlight != null) await inFlight; return; }
        try
        {
            EndPhase(curPhase != null ? new PhaseMeta { Interrupted = true } : null);
            c?.Cancel();
            // a measuring task that crashed (anything but a cancellation or the wait running out) must not stop the session from being closed
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(8)); } catch (Exception) { }
            if (pending.Any(t => t.IsFaulted)) AddNote("task_failed");   // ...but it is not silent: the user is told a measurement stopped early
            try { await Task.WhenAll(traces).WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }  // a failed trace must not keep the session from being finalised
            bool headerFailed = false;
            lock (gate)
            {
                if (hdr != null)
                {
                    hdr.Ended = Clock.Now();
                    // a disk error here must not skip the writer's completion below: the queued measurements would be lost
                    try { store.SaveHeader(hdr); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { headerFailed = true; }
                }
            }
            if (headerFailed) AddNote("header_save_failed");
            if (wr != null) await wr.CompleteAsync();
            if (wr?.Dropped > 0) AddNote("samples_dropped");   // the writer is gone by the next Status: keep what happened
        }
        finally { lock (gate) stopping = false; mine.TrySetResult(); }   // whatever happened, a new session may start now, and a second StopAsync may return
    }

    public void Stop() => StopAsync().GetAwaiter().GetResult();

    /// <summary>Releases the token source of the last session. Stop the session first: a running one is not interrupted here.</summary>
    public void Dispose()
    {
        lock (gate) { if (!Running) { cts?.Dispose(); cts = null; } }
    }

    // ------------------------------------------------------------------ phases (saturation test)
    public void BeginPhase(string name, PhaseMeta? meta = null)
    {
        lock (gate) curPhase = (name, Clock.Now(), meta ?? new PhaseMeta());
    }

    public void EndPhase(PhaseMeta? extra = null)
    {
        (string Name, double T0, PhaseMeta Meta)? p;
        lock (gate) { p = curPhase; curPhase = null; }
        if (p is null) return;
        var m = p.Value.Meta;
        if (extra != null) Merge(m, extra);
        var ph = new Phase { Name = p.Value.Name, T0 = p.Value.T0, T1 = Clock.Now(), Meta = m };
        lock (gate) phases.Add(ph);
        writer?.Phase(ph.Name, ph.T0, ph.T1, m);
    }

    static void Merge(PhaseMeta a, PhaseMeta b)
    {
        foreach (var pr in typeof(PhaseMeta).GetProperties())
        {
            var v = pr.GetValue(b);
            if (v != null) pr.SetValue(a, v);
        }
    }

    // ------------------------------------------------------------------ measurement loops
    void TickGap(double last, CancellationToken ct)
    {
        if (Clock.Now() - last > GapThresholdS)
            MarkNow("gap", "", last, ct);
    }

    /// <summary>Failures a ping loop was still holding back (it had not decided about ICMP yet) when its session stopped. They
    /// are real observations and are saved as observed, unless a newer session has begun in the meantime (they belong to the old one).</summary>
    void EmitHeld(int sessionEpoch, string series, IEnumerable<(double T, string Info)> held)
    {
        foreach (var (t, info) in held)
        {
            lock (gate) { if (epoch != sessionEpoch) return; }
            Emit(series, null, false, info, t);   // no token: the session is closing, its writer is still open
        }
    }

    async Task PingLoop(Target tg, CancellationToken ct)
    {
        var name = $"ping:{tg.Id}";
        var pending = new List<(double T, string Info)>();
        bool decided = false;
        int ep; lock (gate) ep = epoch;
        try
        {
            var mode = "icmp";
            var sw = Stopwatch.StartNew();
            double next = 0, last = Clock.Now();
            IPAddress? addr = null;
            double resolvedAt = 0, lastTcpTry = 0;
            var state = new TargetState { Mode = "icmp" };
            lock (gate) targetState[tg.Id] = state;
            while (!ct.IsCancellationRequested)
            {
                TickGap(last, ct);
                var t = Clock.Now();
                ProbeResult r;
                if (mode == "icmp")
                {
                    if (addr is null || t - resolvedAt > 60)
                    {
                        try { addr = await Probes.ResolveAsync(tg.Host, tg.Family, ct); resolvedAt = t; }
                        catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException)
                        {
                            // a resolver failing at the 60 s renewal says nothing about the host: keep the last address that worked (try again in 10 s);
                            // only a name that never resolved is an error
                            if (addr is not null) resolvedAt = t - 50;
                        }
                    }
                    r = addr is null ? new ProbeResult(false, null, "error") : await Pinger(addr, 1000);
                }
                else r = await Probes.TcpAsync(tg.Host, tg.TcpPort!.Value);
                last = Clock.Now();
                if (mode == "icmp" && !decided)
                {
                    // The first 8 seconds without ANY answer are held back before deciding whether ICMP is filtered.
                    if (r.Ok)
                    {
                        decided = true;
                        foreach (var (ft, fi) in pending) Emit(name, null, false, fi, ft, ct);
                        pending.Clear();
                        Emit(name, r.Ms, true, r.Info, t, ct);
                    }
                    else
                    {
                        pending.Add((t, r.Info));
                        if (pending.Count >= 8)
                        {
                            decided = true;
                            if (tg.TcpPort is int port && (await Probes.TcpAsync(tg.Host, port)).Ok)
                            {
                                mode = "tcp";
                                lock (gate) { state.Mode = "tcp"; state.Port = port; }
                            }
                            else lock (gate) state.NoResponse = true;
                            lastTcpTry = t;
                            foreach (var (ft, _) in pending) Emit(name, null, false, "icmp_no_reply", ft, ct);
                            pending.Clear();
                        }
                    }
                }
                else
                {
                    if (r.Ok) lock (gate) state.NoResponse = false;
                    Emit(name, r.Ms, r.Ok, r.Info, t, ct);
                    // ICMP filtered and the single TCP try failed (network cut at the start, one timeout): try again every 30 s instead of staying on ICMP for good
                    bool noReply; lock (gate) noReply = state.NoResponse;
                    if (mode == "icmp" && !r.Ok && noReply && tg.TcpPort is int rp && t - lastTcpTry >= 30)
                    {
                        lastTcpTry = t;
                        if ((await Probes.TcpAsync(tg.Host, rp)).Ok)
                        {
                            mode = "tcp";
                            lock (gate) { state.Mode = "tcp"; state.Port = rp; state.NoResponse = false; }
                        }
                    }
                }
                next += Interval;
                double wait = next - sw.Elapsed.TotalSeconds;
                if (wait < -5) { next = sw.Elapsed.TotalSeconds; wait = 0; }
                if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            // stopped before it could decide about ICMP: the failures held back are kept (as observed, not relabelled)
            if (!decided && pending.Count > 0) EmitHeld(ep, name, pending);
        }
    }

    async Task DnsLoop(string server, CancellationToken ct)
    {
        try
        {
            string? reference = server != "1.1.1.1" ? "1.1.1.1" : null;
            int i = 0;
            double last = Clock.Now();
            while (!ct.IsCancellationRequested)
            {
                TickGap(last, ct);
                var t0 = Clock.Now();
                var r = await Probes.DnsQueryAsync(server, HitNames[i % HitNames.Length]);
                Emit("dns:sys_hit", r.Ms, r.Ok, r.Info, t0, ct);
                if (i % 3 == 0)  // cold resolution: random name under example.com (reserved for documentation, RFC 2606)
                {
                    var t1 = Clock.Now();
                    r = await Probes.DnsQueryAsync(server, $"na{Random.Shared.NextInt64():x}.example.com", acceptNxdomain: true);
                    Emit("dns:sys_miss", r.Ms, r.Ok, r.Info, t1, ct);
                    if (reference != null)
                    {
                        var t2 = Clock.Now();
                        r = await Probes.DnsQueryAsync(reference, $"na{Random.Shared.NextInt64():x}.example.com", acceptNxdomain: true);
                        Emit("dns:ref_miss", r.Ms, r.Ok, r.Info, t2, ct);
                    }
                }
                i++;
                last = Clock.Now();
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, 5 - (last - t0))), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Byte counters of ONE interface. Never the sum of several: bridges, VM switches and filter bindings count the same bytes again.</summary>
    /// <summary>The name comes with the numbers: two readings may only be subtracted if they belong to the same interface.
    /// An interface that was asked for by name and is gone gives null (no measurement), never another interface's counters.
    /// Only with no preference at all is the busiest physical-looking interface chosen.</summary>
    public static (string Name, long Rx, long Tx)? ReadCounters(string? nic)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && !SysInfo.IsFilterInstance(n.Name)).ToList();
        NetworkInterface? one;
        if (nic != null) one = all.FirstOrDefault(n => n.Name == nic);
        else one = all.Where(n => n.OperationalStatus == OperationalStatus.Up && SysInfo.Kind(n.Name, n.Description, n.NetworkInterfaceType) is "wifi" or "ethernet")
                      .OrderByDescending(n => { var s = n.GetIPv4Statistics(); return s.BytesReceived + s.BytesSent; }).FirstOrDefault();
        if (one is null) return null;
        var st = one.GetIPv4Statistics();
        return (one.Name, st.BytesReceived, st.BytesSent);
    }

    async Task TrafficLoop(string? nic, CancellationToken ct)
    {
        try
        {
            bool noted = false;
            // an adapter being reset throws: that read is skipped, the loop goes on (and says so once)
            (string Name, long Rx, long Tx)? Read()
            {
                try { return CounterReader(nic); }
                catch (NetworkInformationException)
                {
                    if (!noted) { noted = true; AddNote("counters_unreadable"); }
                    return null;
                }
            }
            var first = Read();
            if (first is null)
            {
                // adapter resetting or absent at the start: say so once, then keep trying; the first reading obtained is the reference
                AddNote("no_iface");
                while (first is null) { await Task.Delay(TrafficPollMs, ct); first = Read(); }
            }
            var prev = first.Value;
            double pt = Clock.Now();
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TrafficPollMs, ct);
                var now = Clock.Now();
                var cur0 = Read();
                if (cur0 is null) continue;  // interface momentarily gone (cable pulled, adapter reset): no sample, no fake zero
                var cur = cur0.Value;
                double dt = now - pt;
                if (cur.Name != prev.Name) { prev = cur; pt = now; continue; }  // another interface: its counters cannot be subtracted from the previous one's, start again from here
                if (dt > GapS) { prev = cur; pt = now; continue; }  // sleep: the delta would cover the pause
                if (cur.Rx >= prev.Rx && cur.Tx >= prev.Tx && dt > 0)
                {
                    Emit("net:down_bps", (cur.Rx - prev.Rx) * 8 / dt, true, "", now, ct);
                    Emit("net:up_bps", (cur.Tx - prev.Tx) * 8 / dt, true, "", now, ct);
                }
                prev = cur; pt = now;
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task WifiLoop(CancellationToken ct)
    {
        try
        {
            int ep; lock (gate) ep = epoch;
            string? lastBssid = null;
            bool first = true;       // the details have not been collected yet: only a usable reading clears it
            bool missNoted = false;  // the "unavailable" note is written once, however long the Wi-Fi stays unreadable
            double last = Clock.Now();
            while (!ct.IsCancellationRequested)
            {
                TickGap(last, ct);
                var w = await WifiReader();
                last = Clock.Now();
                if (w is null)
                {
                    if (first && !missNoted) { AddNote("wifi_unavailable"); missNoted = true; }
                }
                else
                {
                    var info = System.Text.Json.JsonSerializer.Serialize(new { channel = w.Channel, band = w.Band, bssid = w.Bssid, radio = w.Radio });
                    if (w.Signal.HasValue) Emit("wifi:signal", w.Signal, true, info, null, ct);   // no value, no sample
                    if (w.RxRate.HasValue) Emit("wifi:rx", w.RxRate, true, "", null, ct);
                    if (w.TxRate.HasValue) Emit("wifi:tx", w.TxRate, true, "", null, ct);
                    if (first)
                    {
                        SetMeta(m => m.Wifi = w, ep);
                        var n = await NeighborReader(w.Channel, w.Bssid);
                        if (n != null) SetMeta(m => m.WifiNeighbors = n, ep);
                        last = Clock.Now();  // the scan takes seconds: it is work, not a system sleep
                    }
                    if (lastBssid != null && !string.IsNullOrEmpty(w.Bssid) && w.Bssid != lastBssid)
                        MarkNow("roam", "", null, ct);
                    if (!string.IsNullOrEmpty(w.Bssid)) lastBssid = w.Bssid;
                    first = false;
                }
                await Task.Delay(WifiPollMs, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------------ on-demand path diagnosis
    /// <summary>Starts the traces for the running session only (false when none runs). The token and the writer are
    /// those of that session: a trace that outlives it can neither reuse a cancelled token nor write into the next session.</summary>
    public bool TraceAsync(IEnumerable<string> hosts)
    {
        var hs = hosts.ToList();
        lock (gate)
        {
            if (!Running || cts is null || writer is null) return false;
            var ct = cts.Token;
            var w = writer;
            traceTasks.Add(Task.Run(async () =>
            {
                try
                {
                    foreach (var h in hs)
                    {
                        // one host failing (anything but the session stopping) is recorded as a failed trace; the next hosts are still traced
                        TraceResult res;
                        try { res = await Probes.TracerouteAsync(h, 20, ct); }
                        catch (Exception e) when (e is not OperationCanceledException) { res = new TraceResult { Error = "failed" }; }
                        w.Trace(Clock.Now(), h, res);
                    }
                }
                catch (OperationCanceledException) { }  // session stopped during the trace
            }));
            return true;
        }
    }

    // ------------------------------------------------------------------ automatic traceroute
    /// <summary>Seconds of continuous degradation before a trace starts on its own, the least time between two, and how many a session may start.</summary>
    public int AutoTraceHoldS { get; set; } = 5;
    public double AutoTraceMinGapS { get; set; } = 120;
    public int AutoTraceMax { get; set; } = 6;
    public const int DegradedWindow = 6, BaselineMin = 20, BaselineMax = 120;

    /// <summary>Is a target degraded right now? <paramref name="samples"/> are its measurements, oldest first. Degraded = at least half of the last
    /// <see cref="DegradedWindow"/> probes lost, or their median latency above three times (and 60 ms over) the median of the up to
    /// <see cref="BaselineMax"/> probes before them. Without enough history there is no baseline: only the loss rule applies.</summary>
    public static bool IsDegraded(IReadOnlyList<Sample> samples)
    {
        if (samples.Count < DegradedWindow) return false;
        var recent = samples.Skip(samples.Count - DegradedWindow).ToList();
        if (recent.Count(s => !s.Ok) * 2 >= DegradedWindow) return true;
        var baseline = samples.Take(samples.Count - DegradedWindow).Where(s => s.Ok && s.V.HasValue).Select(s => s.V!.Value).ToList();
        var now = recent.Where(s => s.Ok && s.V.HasValue).Select(s => s.V!.Value).ToList();
        if (baseline.Count < BaselineMin || now.Count < 4) return false;
        double b = Stats.Median(baseline)!.Value, m = Stats.Median(now)!.Value;
        return m > Math.Max(b * 3, b + 60);
    }

    /// <summary>A lag nobody signalled still gets its path: when a target stays degraded for <see cref="AutoTraceHoldS"/> seconds, the traceroute starts
    /// on its own (marked "auto_lag", never "lag": the user's own marks stay the ones that date an incident). Not during a saturation test phase (the load
    /// is the cause then), at most once per <see cref="AutoTraceMinGapS"/> and <see cref="AutoTraceMax"/> times a session.</summary>
    async Task AutoTraceLoop(CancellationToken ct)
    {
        int degradedFor = 0, started = 0;
        double last = double.NegativeInfinity;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(Interval), ct);
            List<string> bad = new(), hosts;
            bool loadPhase;
            lock (gate)
            {
                loadPhase = curPhase != null;
                hosts = Targets.Where(t => t.Id is "cloudflare" or "custom").Select(t => t.Host).ToList();
                foreach (var tg in Targets)
                    if (live.TryGetValue($"ping:{tg.Id}", out var l) && IsDegraded(l.Skip(Math.Max(0, l.Count - (DegradedWindow + BaselineMax))).ToList())) bad.Add(tg.Id);
            }
            degradedFor = bad.Count > 0 && !loadPhase ? degradedFor + 1 : 0;
            var now = Clock.Now();
            if (degradedFor < AutoTraceHoldS || started >= AutoTraceMax || now - last < AutoTraceMinGapS || hosts.Count == 0) continue;
            started++; last = now; degradedFor = 0;
            MarkNow("auto_lag", string.Join(",", bad), null, ct);
            TraceAsync(hosts);
        }
    }

    // ------------------------------------------------------------------ reading for the UI
    /// <summary>The live samples inserted after <paramref name="after"/> (0 = all), and the cursor to ask from next time. By order of insertion, not
    /// by measurement time: a sample that is emitted late carries an earlier time and would be skipped by a time cursor.</summary>
    public Dictionary<string, List<object?[]>> LiveSince(long after, out long cursor)
    {
        lock (gate)
        {
            cursor = liveSeq;
            return live.ToDictionary(kv => kv.Key, kv => kv.Value.Where(s => s.Seq > after).Select(s => new object?[] { s.T, s.V, s.Ok ? 1 : 0, s.Info }).ToList());
        }
    }

    public Dictionary<string, List<object?[]>> LiveSince(long after) => LiveSince(after, out _);

    public Dictionary<string, LiveTarget> LiveStats(double seconds = 60)
    {
        var t1 = Clock.Now();
        Dictionary<string, List<Sample>> snap;
        lock (gate) snap = live.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        var res = new Dictionary<string, LiveTarget>();
        foreach (var tg in Targets)
        {
            var smp = snap.GetValueOrDefault($"ping:{tg.Id}") ?? new List<Sample>();
            // The failures held back before the ICMP/TCP decision are dropped only if a TCP fallback really took over (as the
            // report and the analysis do); when nothing answered at all they are the unavailability and they count.
            bool tcpTookOver = smp.Any(s => s.Info == "tcp");
            smp = smp.Where(s => s.T >= t1 - seconds && !(tcpTookOver && s.Info == "icmp_no_reply")).ToList();
            TargetState? st;
            lock (gate) targetState.TryGetValue(tg.Id, out st);
            res[tg.Id] = new LiveTarget { Label = tg.Label, Role = tg.Role, Host = tg.Host, Mode = st?.Mode ?? "icmp", Port = st?.Port, NoResponse = st?.NoResponse ?? false, Stats = Stats.Rtt(smp) };
        }
        return res;
    }

    public RecorderStatus Status()
    {
        lock (gate)
            return new RecorderStatus
            {
                Running = Running, Sid = Sid, Started = Started, PlannedS = PlannedS,
                RemainingS = Running ? Math.Max(0, Started + PlannedS - Clock.Now()) : 0,
                // a failed disk write is shown to the user as it happens, not only discovered when the session is read back
                Notes = notes.Concat(writer?.Failure != null ? WriteFailedNote : Array.Empty<string>()).Concat(writer?.Dropped > 0 ? SamplesDroppedNote : Array.Empty<string>()).Distinct().Select(c => Loc.T("note." + c)).ToList(), Phase = curPhase?.Name,
                Marks = marks.TakeLast(50).ToList(), Phases = phases.TakeLast(20).ToList(),
            };
    }
}
