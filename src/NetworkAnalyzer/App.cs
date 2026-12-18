using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NetworkAnalyzer;

public sealed class ApiException : Exception
{
    public int Code { get; }
    public Dictionary<string, object?> Extra { get; }

    public ApiException(string msg, int code = 400, Dictionary<string, object?>? extra = null) : base(msg)
    {
        Code = code;
        Extra = extra ?? new();
    }
}

public static class AppVersion
{
    /// <summary>"1.0.0+abc1234" (version of the csproj + commit given at publish time).</summary>
    public static string Display { get; } = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
    public static string Semver =>Display.Split('+')[0];
}

public sealed class SessionSummary
{
    public int Id { get; set; }
    public double Started { get; set; }
    public double? Ended { get; set; }
    public string Label { get; set; } = "";
    public string Link { get; set; } = "";
    public int PlannedS { get; set; }
    public bool Running { get; set; }
    public Metrics? Metrics { get; set; }
    public bool Loadtest { get; set; }
    public string? Profile { get; set; }
}

/// <summary>Application layer: sessions, saturation test, analyses, settings. No HTTP here (see <see cref="Api"/>).</summary>
public sealed class App
{
    // \z, not $: "$" also matches before a final newline, so "a1.png\n" would have been a valid name
    static readonly Regex ShotRx = new(@"\A[0-9a-f_]+\.(png|jpg|webp)\z", RegexOptions.Compiled);
    static readonly Regex DataUriRx = new(@"^data:image/(png|jpeg|webp);base64,([A-Za-z0-9+/=]+)$", RegexOptions.Compiled);
    static readonly Regex UrlRx = new(@"^https?://[A-Za-z0-9.\-:]+$", RegexOptions.Compiled);
    const int MaxShot = 5_000_000;

    /// <summary>Test seam: called with the request path just before routing.</summary>
    public Action<string>? BeforeRoute { get; set; }

    const long MaxErrorLog = 1_000_000;
    readonly object errLock = new();

    /// <summary>Appends an unexpected request error (time, method, path without query, full exception) to server_errors.log in the data folder.
    /// No body, no query string. At about 1 MB the file becomes server_errors.log.1 (one old copy). Logging never throws.</summary>
    public void LogError(string method, string path, Exception e)
    {
        try
        {
            lock (errLock)
            {
                var file = Path.Combine(Store.DataDir, "server_errors.log");
                Directory.CreateDirectory(Store.DataDir);
                if (File.Exists(file) && new FileInfo(file).Length > MaxErrorLog) File.Move(file, file + ".1", true);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {method} {path}{Environment.NewLine}{e}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }   // a full disk must not turn one error into two
    }

    public SessionStore Store { get; }
    public Trends Trends { get; } = new();
    public ConfigStore Config { get; }
    public Recorder Rec { get; }
    public LoadTest? Load { get; private set; }
    EnvInfo? env;
    double envT;
    readonly object gate = new();

    public App(string? dataDir = null)
    {
        Store = new SessionStore(dataDir);
        Config = new ConfigStore(Store.DataDir);
        Rec = new Recorder(Store);
        Continuous = new ContinuousMonitor(this);
        Experiments = new ExperimentStore(Store.DataDir);
    }

    public ExperimentStore Experiments { get; }

    public ContinuousMonitor Continuous { get; }

    // ------------------------------------------------------------------ environment
    public EnvInfo GetEnv(bool refresh = false)
    {
        if (refresh || env is null || Clock.Now() - envT > 30) { env = SysInfo.Collect(); envT = Clock.Now(); }
        return env;
    }

    // ------------------------------------------------------------------ request helpers
    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        // NaN and Infinity parse fine but slip through Math.Min/Max bounds and (int) casts: only finite numbers pass
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : throw new ApiException(Loc.T("err.invalid_number"));
        if (v.TryGetValue<string>(out var s)) return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.IsFinite(x) ? x : throw new ApiException(Loc.T("err.invalid_number"));
        return null;
    }

    static string? Str(JsonObject b, string k) => b[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ------------------------------------------------------------------ sessions
    public int StartSession(JsonObject body, string labelDefault = "", double minutesDefault = 15)
    {
        lock (gate)
        {
            if (Rec.Running) throw new ApiException(Loc.T("err.running"), 409);
            var cfg = Config.Load();
            MonitorProfile? prof = null;
            if (Str(body, "profile") is { Length: > 0 } pn)   // what the profile holds is the default of whatever the request leaves out
                prof = (cfg.Profiles ?? new()).FirstOrDefault(p => p.Name == pn) ?? throw new ApiException(Loc.T("err.profile_not_found"), 404);
            var custom = Str(body, "custom_target")?.Trim() ?? prof?.Custom ?? cfg.CustomTarget;
            try { Recorder.ParseCustom(custom); }
            catch (ArgumentException e) { throw new ApiException(e.Message); }
            double minutes;
            try { minutes = Math.Min(180.0, Math.Max(1.0, Num(body["minutes"]) ?? prof?.Minutes ?? minutesDefault)); }
            catch (ApiException) { throw new ApiException(Loc.T("err.invalid_duration")); }
            var link = Str(body, "link") ?? prof?.Link ?? "auto";
            if (link is not ("auto" or "wifi" or "ethernet")) throw new ApiException(Loc.T("err.invalid_link"));
            var e2 = GetEnv(refresh: true);
            List<Target> targets;
            try { targets = Recorder.BuildTargets(e2, custom, cfg.GatewayOverride); }
            catch (ArgumentException e) { throw new ApiException(e.Message); }
            var snap = new ConfigSnapshot { Router = cfg.Router, PlanDownMbps = cfg.PlanDownMbps, PlanUpMbps = cfg.PlanUpMbps };
            var label = Str(body, "label");
            label = string.IsNullOrEmpty(label) ? (prof is { Label.Length: > 0 } ? prof.Label : prof?.Name ?? labelDefault) : label;
            if (label.Length > 80) label = label[..80];
            int sid;
            try { sid = Rec.Start(e2, targets, minutes, label, link, snap); }
            catch (InvalidOperationException e) { throw new ApiException(e.Message, 409); }  // still closing the previous session: a clean 409, not a server error, and nothing changed
            if (prof != null)
            {
                var copy = new MonitorProfile { Name = prof.Name, Custom = custom, Minutes = (int)Math.Round(minutes), Label = label, Link = link };   // what was USED, not what the profile says now
                Rec.SetMeta(m => m.Profile = copy);
            }
            if (custom != cfg.CustomTarget) Config.Update(c => c.CustomTarget = custom);  // only once the start is accepted
            Load = null;
            return sid;
        }
    }

    public async Task<int?> StopSessionAsync()
    {
        if (Load is { State: "running" })
        {
            Load.Cancel();
            // whatever the load test ends with (timeout, cancellation, a fault), the recording below must still be stopped and saved
            if (Load.Task != null) try { await Load.Task.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        }
        var sid = Rec.Sid;
        bool was = Rec.Running;
        await Rec.StopAsync();
        if (was && sid.HasValue) PersistMetrics(sid.Value);
        return sid;
    }

    public object Mark(string? note)
    {
        bool auto = false;
        // check and start are one step: two simultaneous marks must not both try to start (the second would get a 409 and lose its mark)
        lock (gate) { if (!Rec.Running) { StartSession(new JsonObject(), Loc.T("label.auto_mark")); auto = true; } }
        Rec.MarkNow("lag", (note ?? "").Length > 200 ? note![..200] : note ?? "");
        var hosts = Rec.Targets.Where(t => t.Id is "cloudflare" or "custom").Select(t => t.Host).ToList();
        Rec.TraceAsync(hosts);
        return new { auto_started = auto, traceroute = hosts };
    }

    // ------------------------------------------------------------------ saturation test
    public LoadConfig LoadCfg(JsonObject body)
    {
        var c = new LoadConfig();
        int Clamp(string k, int lo, int hi, int cur) => Num(body[k]) is { } v ? (int)Math.Min(hi, Math.Max(lo, v)) : cur;
        try
        {
            c.Streams = Clamp("streams", 1, 8, c.Streams);
            c.CapDownMb = Clamp("cap_down_mb", 10, 2000, c.CapDownMb);
            c.CapUpMb = Clamp("cap_up_mb", 10, 1000, c.CapUpMb);
            if (body["phase_s"] != null) c.Phases = LoadConfig.DefaultPhases(Clamp("phase_s", 5, 30, 15));
        }
        catch (ApiException) { throw new ApiException(Loc.T("err.invalid_loadtest")); }
        var url = Str(body, "base_url");
        if (!string.IsNullOrEmpty(url))
        {
            if (!UrlRx.IsMatch(url)) throw new ApiException(Loc.T("err.invalid_server_url"));
            c.BaseUrl = url;
        }
        var pair = Str(body, "pair_code");
        if (!string.IsNullOrEmpty(pair))
        {
            if (!Regex.IsMatch(pair, @"\A\d{6}\z")) throw new ApiException(Loc.T("err.invalid_pair_code"));
            c.PairCode = pair;
        }
        return c;
    }

    // ------------------------------------------------------------------ test server for a second PC (NET600.8)
    public LanServer Lan { get; } = new();

    public async Task<object> StartLan(JsonObject body)
    {
        if (!(body["confirm"] is JsonValue cv && cv.TryGetValue<bool>(out var ok) && ok)) throw new ApiException(Loc.T("err.lan_confirm"), 412);
        int Get(string k, int lo, int hi, int def)
        {
            var v = Num(body[k]);
            if (v is null) return def;
            if (v != Math.Floor(v.Value) || v < lo || v > hi) throw new ApiException(Loc.T("err.invalid_lan"));
            return (int)v.Value;
        }
        return await Lan.StartAsync(Get("port", 1024, 65535, LanServer.DefaultPort), Get("minutes", 1, LanServer.MaxMinutes, LanServer.DefaultMinutes), Get("cap_mb", 50, LanServer.MaxCapMb, LanServer.DefaultCapMb));
    }

    public LoadEstimate Estimate(JsonObject body)
    {
        var cfg = Config.Load();
        return LoadTest.Estimate(LoadCfg(body), cfg.PlanDownMbps, cfg.PlanUpMbps);
    }

    public LoadEstimate StartLoadtest(JsonObject body)
    {
        var lc = LoadCfg(body);
        var live = Config.Load();
        var est = LoadTest.Estimate(lc, live.PlanDownMbps, live.PlanUpMbps);
        if (!(body["confirm"] is JsonValue cv && cv.TryGetValue<bool>(out var ok) && ok))
            throw new ApiException(Loc.T("err.confirm_required"), 412, new() { ["estimate"] = est });
        lock (gate)  // check, session start and Load assignment are one step: two simultaneous requests cannot both start a test
        {
            if (Load is { State: "running" }) throw new ApiException(Loc.T("err.test_running"), 409);
            AfterLoadtestCheck?.Invoke();
            if (!Rec.Running)
                StartSession(new JsonObject { ["minutes"] = est.DurationS / 60.0 + 1, ["link"] = Str(body, "link") ?? "auto", ["label"] = Str(body, "label") ?? Loc.T("label.saturation_test") }, Loc.T("label.saturation_test"));
            else if (Rec.Status().RemainingS < est.DurationS + 5)
                throw new ApiException(Loc.T("err.session_too_short", est.DurationS), 409);
            Load = new LoadTest(Rec, lc);
            Load.Start();
            return est;
        }
    }

    /// <summary>Test seam: called under the lock, right after the "already running" check.</summary>
    public Action? AfterLoadtestCheck { get; set; }

    // ------------------------------------------------------------------ analyses
    public AppConfig CfgFor(SessionData d) => Diagnose.ConfigFor(d, Config.Load());

    public (SessionData Data, Analysis A) AnalysisOf(int sid)
    {
        var d = Store.Load(sid) ?? throw new ApiException(Loc.T("err.session_not_found"), 404);
        return (d, Diagnose.Analyze(d, CfgFor(d)));
    }

    public Metrics PersistMetrics(int sid)
    {
        var (_, a) = AnalysisOf(sid);
        var h = Store.LoadHeader(sid);
        if (h != null) { h.Meta.Metrics = a.Metrics; Store.SaveHeader(h); }
        return a.Metrics;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> failedAnalysis = new();

    public List<SessionSummary> Sessions()
    {
        var res = new List<SessionSummary>();
        foreach (var h in Store.List())
        {
            bool running = Rec.Running && Rec.Sid == h.Id;
            var m = h.Meta.Metrics;
            if (m is null && !running && h.Ended != null && !failedAnalysis.ContainsKey(h.Id))
            {
                try { m = PersistMetrics(h.Id); }
                catch (Exception e)  // one unreadable session must not hide all the others: it is listed without metrics...
                {
                    failedAnalysis.TryAdd(h.Id, 0);   // ...is not analysed again at every listing (until the next start)...
                    LogError("ANALYSE", $"session {h.Id}", e);   // ...and leaves a trace for whoever looks for the cause
                }
            }
            res.Add(new SessionSummary { Id = h.Id, Started = h.Started, Ended = h.Ended, Label = h.Label, Link = h.Link, PlannedS = h.PlannedS, Running = running, Metrics = m, Loadtest = h.Meta.Loadtest != null, Profile = h.Meta.Profile?.Name });
        }
        return res;
    }

    public object SeriesPayload(int sid)
    {
        var d = Store.Load(sid) ?? throw new ApiException(Loc.T("err.session_not_found"), 404);
        return new
        {
            started = d.Started, ended = d.EndOrLast, targets = d.Targets, marks = d.Marks, phases = d.Phases,
            series = d.Series.ToDictionary(kv => kv.Key, kv => kv.Value.Select(s => new object?[] { s.T, s.V, s.Ok ? 1 : 0 }).ToList()),
        };
    }

    public object SessionDetail(int sid)
    {
        var (d, a) = AnalysisOf(sid);
        var meta = new SessionMeta { Env = d.Meta.Env, Targets = d.Meta.Targets, IntervalS = d.Meta.IntervalS, Wifi = d.Meta.Wifi, WifiNeighbors = d.Meta.WifiNeighbors, Loadtest = d.Meta.Loadtest, Metrics = d.Meta.Metrics };
        return new { session = new { id = d.Id, started = d.Started, ended = d.EndOrLast, label = d.Label, link = d.Link, planned_s = d.PlannedS, meta }, analysis = a };
    }

    public object RouterView()
    {
        var cfg = Config.Load();
        (double? Down, double? Up) meas = (null, null);
        double worst = 0;
        int? sid = null;
        foreach (var s in Sessions())
        {
            var m = s.Metrics;
            if (s.Loadtest && m != null && (m.DownMbps is > 0 || m.UpMbps is > 0))
            {
                meas = (m.DownMbps, m.UpMbps);
                worst = Math.Max(m.BloatDown ?? 0, m.BloatUp ?? 0);
                sid = s.Id;
                break;
            }
        }
        return new { config = cfg.Router, analysis = RouterQos.Analysis(cfg.Router, meas, cfg, worst), measures_from_session = sid, measured = new { down = meas.Down, up = meas.Up }, qos_types = RouterQos.QosTypes };
    }

    // ------------------------------------------------------------------ guided experiments (Wi-Fi vs Ethernet, QoS off vs on)
    public Experiment CreateExperiment(JsonObject body)
    {
        string Text(string k, int max) { var s = (Str(body, k) ?? "").Trim(); if (s.Length == 0 || s.Length > max) throw new ApiException(Loc.T("err.invalid_experiment")); return s; }
        string Link(string k) { var s = Str(body, k) ?? "auto"; if (s is not ("auto" or "wifi" or "ethernet")) throw new ApiException(Loc.T("err.invalid_link")); return s; }
        var reps = Num(body["reps"]) ?? 3;
        if (reps != Math.Floor(reps) || reps < 2 || reps > 5) throw new ApiException(Loc.T("err.invalid_experiment"));
        var e = new Experiment { Name = Text("name", 60), Reps = (int)reps, A = new() { Label = Text("a_label", 30), Link = Link("a_link") }, B = new() { Label = Text("b_label", 30), Link = Link("b_link") } };
        if (string.Equals(e.A.Label, e.B.Label, StringComparison.OrdinalIgnoreCase)) throw new ApiException(Loc.T("err.invalid_experiment"));
        return Experiments.Create(e);
    }

    /// <summary>Where the experiment stands: the next step with the connection it needs, the connection that is active now, the data the step will use,
    /// and, once both variants have at least one finished test, their comparison (median gap and spread between repetitions, as in the history).</summary>
    public object ExperimentState(int id)
    {
        var e = Experiments.Get(id) ?? throw new ApiException(Loc.T("err.experiment_not_found"), 404);
        var sessions = Sessions().ToDictionary(s => s.Id);
        var runs = e.Runs.OrderBy(r => r.Rep).ThenBy(r => r.Variant).Select(r => new
        {
            variant = r.Variant, rep = r.Rep, session = r.Session,
            running = sessions.TryGetValue(r.Session, out var s) && s.Running,
            valid = sessions.TryGetValue(r.Session, out var s2) && s2.Metrics != null,
        }).ToList();
        // doubles: App.Num reads a number node that was built here only as a double
        JsonArray Ids(string v) => new(runs.Where(r => r.variant == v && r.valid).Select(r => (JsonNode?)JsonValue.Create((double)r.session)).ToArray());
        object? compare = runs.Any(r => r.variant == "a" && r.valid) && runs.Any(r => r.variant == "b" && r.valid) ? Compare(new JsonObject { ["a"] = Ids("a"), ["b"] = Ids("b") }) : null;
        var next = e.Next();
        var activeKind = GetEnv().Active?.Kind;
        object? step = next is { } n ? new { variant = n.Variant, rep = n.Rep, label = e.Variant(n.Variant).Label, link = e.Variant(n.Variant).Link, link_ok = e.Variant(n.Variant).Link == "auto" || e.Variant(n.Variant).Link == activeKind } : null;
        return new { experiment = e, runs, step, active_link = activeKind, busy = Rec.Running, estimate = Estimate(new JsonObject()), compare };
    }

    public object StartExperimentStep(JsonObject body)
    {
        var e = Experiments.Get((int)(Num(body["id"]) ?? -1)) ?? throw new ApiException(Loc.T("err.experiment_not_found"), 404);
        var (variant, rep) = e.Next() ?? throw new ApiException(Loc.T("err.experiment_complete"), 409);
        var v = e.Variant(variant);
        if (Rec.Running) throw new ApiException(Loc.T("err.running"), 409);
        if (v.Link != "auto")
        {
            var kind = GetEnv(refresh: true).Active?.Kind;
            if (kind != v.Link) throw new ApiException(Loc.T("err.exp_link", kind ?? "?", v.Link), 409);   // the test would be filed under the wrong variant
        }
        var est = StartLoadtest(new JsonObject { ["confirm"] = body["confirm"]?.DeepClone(), ["link"] = v.Link, ["label"] = $"{e.Name} — {v.Label} #{rep}" });
        Experiments.AddRun(e.Id, variant, rep, Rec.Sid!.Value);
        return new { estimate = est, variant, rep };
    }

    public object Compare(JsonObject body)
    {
        // a session without metrics (still running, unreadable) is not a session to compare: it must not raise n_a / n_b with an empty record
        var byId = Sessions().Where(s => s.Metrics != null).ToDictionary(s => s.Id, s => s.Metrics!);
        var skipped = new List<int>();
        List<Metrics> Group(string k)
        {
            var ids = (body[k] as JsonArray ?? new JsonArray()).Select(n => (int?)Num(n)).Where(i => i.HasValue).Select(i => i!.Value).ToList();
            skipped.AddRange(ids.Where(i => !byId.ContainsKey(i)));
            return ids.Where(byId.ContainsKey).Select(i => byId[i]).ToList();
        }
        var a = Group("a");
        var b = Group("b");
        return new Dictionary<string, object> { ["rows"] = Diagnose.Compare(a, b), ["n_a"] = a.Count, ["n_b"] = b.Count, ["skipped"] = skipped.Distinct().ToList() };
    }

    public void DeleteOrLabel(int sid, string action, JsonObject body)
    {
        if (Rec.Running && Rec.Sid == sid) throw new ApiException(Loc.T("err.stop_first"), 409);
        if (action == "delete") { Store.Delete(sid); Trends.Forget(sid); }
        else
        {
            var h = Store.LoadHeader(sid) ?? throw new ApiException(Loc.T("err.session_not_found"), 404);
            var l = Str(body, "label") ?? "";
            h.Label = l.Length > 80 ? l[..80] : l;
            Store.SaveHeader(h);
        }
    }

    // ------------------------------------------------------------------ router screenshots
    string ShotsDir() => Directory.CreateDirectory(Path.Combine(Store.DataDir, "router_shots")).FullName;

    public string AddShot(string? dataUri)
    {
        // the size is judged on the text, before the regex copies it and before it is decoded: MaxShot bytes are at most 4/3 of that in base64 plus the prefix
        if (dataUri is { Length: > (MaxShot + 2) / 3 * 4 + 32 }) throw new ApiException(Loc.T("err.image_too_large"));
        var m = DataUriRx.Match(dataUri ?? "");
        if (!m.Success) throw new ApiException(Loc.T("err.invalid_image"));
        byte[] raw;
        try { raw = Convert.FromBase64String(m.Groups[2].Value); }
        catch (FormatException) { throw new ApiException(Loc.T("err.invalid_image")); }
        if (raw.Length > MaxShot) throw new ApiException(Loc.T("err.image_too_large"));
        var name = $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{RandomNumberGenerator.GetHexString(8, lowercase: true)}.{(m.Groups[1].Value == "jpeg" ? "jpg" : m.Groups[1].Value)}";
        File.WriteAllBytes(Path.Combine(ShotsDir(), name), raw);
        Config.Update(c => { c.Router ??= new RouterConfig(); c.Router.Screenshots.Add(name); });
        return name;
    }

    public void DelShot(string? name)
    {
        if (name is null || !ShotRx.IsMatch(name)) throw new ApiException(Loc.T("err.invalid_name"));
        // the file first: a capture that cannot be erased (locked) stays listed, and the user is told, instead of lingering on disk unreferenced and unannounced
        try { File.Delete(Path.Combine(ShotsDir(), Path.GetFileName(name))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ApiException(Loc.T("err.shot_not_deleted")); }
        Config.Update(c => c.Router?.Screenshots.RemoveAll(n => n == name));
    }

    public (byte[] Bytes, string Mime)? ReadShot(string name)
    {
        if (!ShotRx.IsMatch(name)) return null;
        var p = Path.Combine(ShotsDir(), Path.GetFileName(name));  // ShotRx already allows no separator; GetFileName keeps it so if the pattern is ever loosened
        if (!File.Exists(p)) return null;
        return (File.ReadAllBytes(p), "image/" + (name.EndsWith(".png") ? "png" : name.EndsWith(".jpg") ? "jpeg" : "webp"));
    }

    public List<(string Name, string Uri)> ShotsForReport()
    {
        var res = new List<(string, string)>();
        foreach (var n in Config.Load().Router?.Screenshots ?? new())
            if (ReadShot(n) is { } s) res.Add((n, $"data:{s.Mime};base64,{Convert.ToBase64String(s.Bytes)}"));
        return res;
    }

    // ------------------------------------------------------------------ settings
    static readonly string[] HostKeys = { "custom_target", "gateway_override" };
    static readonly string[] PlanKeys = { "plan_down_mbps", "plan_up_mbps" };

    public const int MaxProfiles = 20;

    /// <summary>The whole list at once (the page sends the list it shows). Names are unique, whatever the case.</summary>
    static List<MonitorProfile> ParseProfiles(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count > MaxProfiles) throw new ApiException(Loc.T("err.invalid_profile"));
        var res = new List<MonitorProfile>();
        foreach (var n in arr)
        {
            if (n is not JsonObject o) throw new ApiException(Loc.T("err.invalid_profile"));
            var name = (Str(o, "name") ?? "").Trim();
            var custom = (Str(o, "custom") ?? "").Trim();
            var label = Str(o, "label") ?? "";
            var link = Str(o, "link") ?? "auto";
            var mins = Num(o["minutes"]) ?? 15;
            if (name.Length is 0 or > 30 || label.Length > 80 || link is not ("auto" or "wifi" or "ethernet") || mins != Math.Floor(mins) || mins < 1 || mins > 180
                || res.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new ApiException(Loc.T("err.invalid_profile"));
            try { Recorder.ParseCustom(custom); } catch (ArgumentException e) { throw new ApiException(e.Message); }
            res.Add(new MonitorProfile { Name = name, Custom = custom, Minutes = (int)mins, Label = label, Link = link });
        }
        return res;
    }

    public AppConfig SaveConfig(JsonObject body)
    {
        return Config.Update(c =>
        {
            foreach (var k in HostKeys)
            {
                if (!body.ContainsKey(k)) continue;
                var raw = body[k];
                if (raw is not null && !(raw is JsonValue rv && rv.TryGetValue<string>(out _))) throw new ApiException(Loc.T("err.invalid_host", raw.ToJsonString()));
                var v = (raw?.GetValue<string>() ?? "").Trim();
                if (k == "custom_target")
                {
                    try { Recorder.ParseCustom(v); } catch (ArgumentException e) { throw new ApiException(e.Message); }
                    c.CustomTarget = v;
                }
                else
                {
                    if (v.Length > 0)
                    {
                        try { Probes.ValidateHost(v); }   // err.invalid_host for an address that cannot be a host, as for the custom target above
                        catch (ArgumentException e) { throw new ApiException(e.Message); }
                    }
                    c.GatewayOverride = v;
                }
            }
            if (body.ContainsKey("continuous_enabled"))
                c.ContinuousEnabled = body["continuous_enabled"] is JsonValue cv && cv.TryGetValue<bool>(out var on) ? on : throw new ApiException(Loc.T("err.invalid_number"));
            foreach (var (k, lo, hi) in new[] { ("continuous_keep_hours", 1, 720), ("continuous_max_mb", 50, 100_000) })
            {
                if (body[k] is null) continue;   // absent or empty: unchanged
                var n = Num(body[k]);
                if (n is not { } nv || nv != Math.Floor(nv) || nv < lo || nv > hi) throw new ApiException(Loc.T("err.invalid_number"));
                if (k == "continuous_keep_hours") c.ContinuousKeepHours = (int)nv; else c.ContinuousMaxMb = (int)nv;
            }
            if (body.ContainsKey("profiles")) c.Profiles = ParseProfiles(body["profiles"]);
            if (body.ContainsKey("mark_hotkey"))
            {
                var raw = body["mark_hotkey"];
                if (raw is not null && !(raw is JsonValue hv && hv.TryGetValue<string>(out _))) throw new ApiException(Loc.T("err.invalid_hotkey", raw.ToJsonString()));
                var text = (raw?.GetValue<string>() ?? "").Trim();
                if (text.Length == 0) c.MarkHotkey = "";   // switched off
                else c.MarkHotkey = Hotkey.Normalize(text) ?? throw new ApiException(Loc.T("err.invalid_hotkey", text));
            }
            foreach (var k in PlanKeys)
            {
                if (!body.ContainsKey(k)) continue;
                double? v = body[k] is JsonValue jv && jv.TryGetValue<string>(out var s) && s == "" ? null : Num(body[k]);
                if (v is <= 0 or > 100_000) throw new ApiException(Loc.T("err.invalid_number"));  // a subscription speed is a positive, realistic number (or empty)
                if (k == "plan_down_mbps") c.PlanDownMbps = v; else c.PlanUpMbps = v;
            }
            if (body["router"] is JsonObject r)
            {
                RouterConfig rc;
                try { rc = Json.From<RouterConfig>(r.ToJsonString()) ?? new RouterConfig(); }
                catch (JsonException) { throw new ApiException(Loc.T("err.invalid_router")); }
                rc.QosType ??= "unknown";
                rc.Unit ??= "Mbps";
                if (!RouterQos.QosTypes.Contains(rc.QosType) || rc.Unit is not ("Kbps" or "Mbps" or "Gbps")
                    || (!string.IsNullOrEmpty(rc.SqmAvailable) && !RouterConfig.SqmValues.Contains(rc.SqmAvailable))) throw new ApiException(Loc.T("err.invalid_qos_value"));
                rc.PriorityDevices ??= new();
                rc.BandwidthRules ??= new();
                rc.Screenshots = c.Router?.Screenshots ?? new();
                c.Router = rc;
            }
        });
    }
}
