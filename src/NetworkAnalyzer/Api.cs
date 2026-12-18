using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NetworkAnalyzer;

public sealed record Raw(byte[] Body, string ContentType, Dictionary<string, string>? Headers = null);

/// <summary>
/// Local web server (127.0.0.1 only): interface + JSON API. Protections: loopback listener only; Host header checked
/// (anti DNS-rebinding); requests that change something require Content-Type: application/json (another web site cannot send
/// that without a CORS grant, which this server never gives).
/// </summary>
public static class Api
{
    const int MaxBody = 8_000_000;
    static readonly Regex SessionRx = new(@"^/api/session/(\d+)(?:/(\w+)(?:\.(\w+))?)?$", RegexOptions.Compiled);
    static readonly Regex ShotRx = new(@"^/api/router/shot/([0-9a-f_]+\.(?:png|jpg|webp))$", RegexOptions.Compiled);
    static readonly Regex SessionActionRx = new(@"^/api/session/(\d+)/(delete|label)$", RegexOptions.Compiled);

    static readonly Lazy<byte[]> indexBytes = new(() =>
    {
        // the page is an embedded resource: it cannot change while the program runs
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });

    /// <summary>The web page, as served (UTF-8), read once.</summary>
    public static byte[] IndexBytes => indexBytes.Value;

    public static async Task<(WebApplication Web, int Port)> StartAsync(App app, int port, int tries = 20)
    {
        Exception? last = null;
        for (int p = port; p < port + tries && p <= 65535; p++)  // never past the last valid port
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, p));
            var web = builder.Build();
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"127.0.0.1:{p}", $"localhost:{p}", $"[::1]:{p}" };
            // Browsers omit the default port from the Host header: on port 80 they send "localhost", not "localhost:80".
            if (p == 80) { allowed.Add("127.0.0.1"); allowed.Add("localhost"); allowed.Add("[::1]"); }
            web.Run(ctx => Handle(app, allowed, ctx));
            try
            {
                await web.StartAsync();
                if (p != 0) return (web, p);
                // port 0: the system picked a free one; read it back, and let that address in
                var bound = new Uri(web.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                    .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
                foreach (var host in new[] { "127.0.0.1", "localhost", "[::1]" }) allowed.Add($"{host}:{bound}");
                return (web, bound);
            }
            // "address in use" is an IOException; a port the system forbids (excluded range, privileged port) is a SocketException: both mean "try the next one"
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException) { last = e; await web.DisposeAsync(); }
        }
        throw new InvalidOperationException(Loc.T("err.no_free_port", port.ToString(), (port + tries - 1).ToString()), last);
    }

    static async Task Write(HttpContext ctx, int code, object body, string ctype = "application/json; charset=utf-8", Dictionary<string, string>? extra = null)
    {
        byte[] bytes = body switch
        {
            byte[] b => b,
            string s => Encoding.UTF8.GetBytes(s),
            _ => JsonSerializer.SerializeToUtf8Bytes(body, Json.Options),
        };
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = ctype;
        ctx.Response.ContentLength = bytes.Length;
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        // no other site may frame this interface (click hijacking of "stop the session", "start the load test"): the page never frames itself either
        ctx.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        foreach (var (k, v) in extra ?? new()) ctx.Response.Headers[k] = v;
        await ctx.Response.Body.WriteAsync(bytes);
    }

    static async Task Handle(App app, HashSet<string> allowed, HttpContext ctx)
    {
        Loc.Lang = ctx.Request.Query["lang"].FirstOrDefault() ?? ctx.Request.Headers["X-Lang"].FirstOrDefault() ?? Loc.Default;  // English unless French is asked for
        if (!allowed.Contains(ctx.Request.Host.Value ?? "")) { await Write(ctx, 403, new { error = Loc.T("err.forbidden_host") }); return; }
        var method = ctx.Request.Method;
        var path = ctx.Request.Path.Value ?? "/";
        var q = ctx.Request.Query.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        var body = new JsonObject();
        if (method == "POST")
        {
            if (!(ctx.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) { await Write(ctx, 415, new { error = Loc.T("err.content_type") }); return; }
            if ((ctx.Request.ContentLength ?? 0) > MaxBody) { await Write(ctx, 413, new { error = Loc.T("err.too_large") }); return; }
            // Kestrel's own default is 30 MB: bring it down to ours so the transport stops reading, and the connection is closed, once it is crossed
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } lim) lim.MaxRequestBodySize = MaxBody;
            try
            {
                // read by blocks and counted: a body without Content-Length (chunked) is refused as soon as it passes the limit, not after being copied whole
                using var ms = new MemoryStream();
                var block = new byte[65536];
                int got;
                while ((got = await ctx.Request.Body.ReadAsync(block)) > 0)
                {
                    if (ms.Length + got > MaxBody) { ctx.Response.Headers.Connection = "close"; await Write(ctx, 413, new { error = Loc.T("err.too_large") }); return; }
                    ms.Write(block, 0, got);
                }
                var node = ms.Length == 0 ? new JsonObject() : JsonNode.Parse(ms.ToArray());
                if (node is not JsonObject o) { await Write(ctx, 400, new { error = Loc.T("err.object_expected") }); return; }
                body = o;
            }
            catch (JsonException) { await Write(ctx, 400, new { error = Loc.T("err.invalid_json") }); return; }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException e) when (e.StatusCode == 413) { await Write(ctx, 413, new { error = Loc.T("err.too_large") }); return; }
        }
        else if (method != "GET") { await Write(ctx, 405, new { error = Loc.T("err.method") }); return; }
        try
        {
            app.BeforeRoute?.Invoke(path);
            var res = await Route(app, method, path, q, body);
            if (res is Raw r) await Write(ctx, 200, r.Body, r.ContentType, r.Headers);
            else await Write(ctx, 200, res);
        }
        catch (ApiException e)
        {
            var d = new Dictionary<string, object?> { ["error"] = e.Message };
            foreach (var (k, v) in e.Extra) d[k] = v;
            await Write(ctx, e.Code, d);
        }
        catch (Exception e)  // a request error must never stop the server
        {
            app.LogError(method, path, e);   // ...but it leaves a trace for whoever has to find the cause
            await Write(ctx, 500, new { error = Loc.T("err.internal") });   // translated and generic: the type, message and paths stay in the log
        }
    }

    static double ParseDouble(string? s, double dflt) => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : dflt;

    public static async Task<object> Route(App app, string method, string path, Dictionary<string, string> q, JsonObject body)
    {
        var rec = app.Rec;
        if (method == "GET")
        {
            if (path == "/") return new Raw(IndexBytes, "text/html; charset=utf-8");
            if (path == "/favicon.ico") return new Raw(Array.Empty<byte>(), "image/x-icon");
            if (path == "/api/identity") return new { app = "NetworkAnalyzer", version = AppVersion.Display };
            if (path == "/api/env")
            {
                var e = app.GetEnv(q.GetValueOrDefault("refresh") == "1");
                return new { interfaces = e.Interfaces, active = e.Active, vpn = e.Vpn, ipv6_global = e.Ipv6Global, platform = e.Platform, notes = SysInfo.Notes(e) };
            }
            if (path == "/api/live")
            {
                // `since` is the cursor of the previous answer (insertion order), not a time
                long since = long.TryParse(q.GetValueOrDefault("since"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var sc) ? sc : 0;
                var series = rec.LiveSince(since, out var cursor);
                return new
                {
                    now = Clock.Now(), status = rec.Status(), stats = rec.Running ? rec.LiveStats(60) : new Dictionary<string, LiveTarget>(),
                    series, cursor, loadtest = app.Load?.Status(), targets = rec.Targets, version = AppVersion.Semver, data_dir = app.Store.DataDir,
                };
            }
            if (path == "/api/config")
            {
                var node = JsonSerializer.SerializeToNode(app.Config.Load(), Json.Options)!.AsObject();
                node["load_problem"] = app.Config.LoadProblem;   // null when the settings loaded fine: the page shows a warning otherwise
                return node;
            }
            if (path == "/api/loadtest/estimate")
            {
                var b = new JsonObject();
                foreach (var (k, v) in q) b[k] = JsonValue.Create(v);  // App.Num reads numeric strings (decimal, negative) itself
                return app.Estimate(b);
            }
            if (path == "/api/sessions") return app.Sessions();
            if (path == "/api/evidence.html")
            {
                // ids=3,5: one or several sessions, at most 10 (one or two pages each would no longer be a short file)
                var ids = (q.TryGetValue("ids", out var raw) ? raw : "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => int.TryParse(x, out var n) ? n : -1).Distinct().ToList();
                if (ids.Count == 0 || ids.Count > 10 || ids.Any(x => x < 0)) throw new ApiException(Loc.T("err.invalid_ids"));
                var list = ids.Select(app.AnalysisOf).ToList();
                var ev = Report.EvidenceHtml(list, AppVersion.Semver);
                if (q.GetValueOrDefault("anon") == "1") ev = Report.AnonBanner(Anonymizer.For(list.Select(x => x.Data), app.Config.Load()).Apply(ev));
                return new Raw(Encoding.UTF8.GetBytes(ev), "text/html; charset=utf-8", new() { ["Content-Disposition"] = "inline; filename=\"evidence.html\"" });
            }
            if (path == "/api/lan") return app.Lan.Status();
            if (path == "/api/experiments") return app.Experiments.List();
            if (path == "/api/experiment") return app.ExperimentState(int.TryParse(q.GetValueOrDefault("id"), out var xid) ? xid : -1);
            if (path == "/api/trends") return app.Trends.Grid(app.Store, q.TryGetValue("link", out var tl) ? tl : null);
            if (path == "/api/router") return app.RouterView();
            var ms = ShotRx.Match(path);
            if (ms.Success)
            {
                var s = app.ReadShot(ms.Groups[1].Value) ?? throw new ApiException(Loc.T("err.not_found"), 404);
                return new Raw(s.Bytes, s.Mime);
            }
            var m = SessionRx.Match(path);
            if (m.Success)
            {
                if (!int.TryParse(m.Groups[1].Value, out int sid)) throw new ApiException(Loc.T("err.session_not_found"), 404);  // too big for an id: no such session
                string? sub = m.Groups[2].Success ? m.Groups[2].Value : null, ext = m.Groups[3].Success ? m.Groups[3].Value : null;
                if (sub is null) return app.SessionDetail(sid);
                if (sub == "series") return app.SeriesPayload(sid);
                // the route is checked first: an unknown one costs nothing, and the CSV (raw data) needs no analysis
                if ((sub, ext) is not (("export", "csv") or ("export", "json") or ("report", "html"))) throw new ApiException(Loc.T("err.not_found"), 404);
                // anon=1: the same text, run through the one masking step (addresses, names, free texts; no screenshots).
                // preview=1: shown in the browser instead of downloaded, so the user reads what would be shared.
                bool anon = q.GetValueOrDefault("anon") == "1", preview = q.GetValueOrDefault("preview") == "1";
                string Disp(string file) => (preview ? "inline" : "attachment") + $"; filename=\"{(anon ? "anonymised_" : "")}{file}\"";
                if (sub == "export" && ext == "csv")
                {
                    var raw = app.Store.Load(sid) ?? throw new ApiException(Loc.T("err.session_not_found"), 404);
                    var csv = Report.ExportCsv(raw);
                    if (anon) csv = Anonymizer.For(new[] { raw }).Apply(csv);
                    return new Raw(Encoding.UTF8.GetBytes(csv), preview ? "text/plain; charset=utf-8" : "text/csv; charset=utf-8", new() { ["Content-Disposition"] = Disp($"measurements_session_{sid}.csv") });
                }
                var (d, a) = app.AnalysisOf(sid);
                if (sub == "export" && ext == "json")
                {
                    var json = Report.ExportJson(d, a);
                    if (anon) json = Anonymizer.For(new[] { d }, app.CfgFor(d)).Apply(json);
                    return new Raw(Encoding.UTF8.GetBytes(json), preview ? "text/plain; charset=utf-8" : "application/json; charset=utf-8", new() { ["Content-Disposition"] = Disp($"session_{sid}.json") });
                }
                if (sub == "report" && ext == "html")
                {
                    var cfgForReport = app.CfgFor(d);
                    var html = Report.Html(d, a, cfgForReport, anon ? null : app.ShotsForReport(), AppVersion.Semver);
                    if (anon) html = Report.AnonBanner(Anonymizer.For(new[] { d }, cfgForReport).Apply(html));
                    return new Raw(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", new() { ["Content-Disposition"] = $"inline; filename=\"{(anon ? "anonymised_" : "")}report_session_{sid}.html\"" });
                }
            }
            throw new ApiException(Loc.T("err.not_found"), 404);
        }

        switch (path)
        {
            case "/api/session/start":
                await app.Continuous.YieldToManualAsync();   // a continuous segment would hold the recorder: it stops, the user's own session takes over
                return new { sid = app.StartSession(body) };
            case "/api/lan/start": return await app.StartLan(body);
            case "/api/lan/stop": await app.Lan.StopAsync(); return app.Lan.Status();
            case "/api/experiment/create": return app.CreateExperiment(body);
            case "/api/experiment/start": return app.StartExperimentStep(body);
            case "/api/experiment/delete": app.Experiments.Delete((int)(App.Num(body["id"]) ?? -1)); return new { ok = true };
            case "/api/session/stop": return new { sid = await app.StopSessionAsync() };
            case "/api/mark": return app.Mark(body["note"] is JsonValue nv && nv.TryGetValue<string>(out var note) ? note : null);
            case "/api/loadtest/start": return new { estimate = app.StartLoadtest(body) };
            case "/api/loadtest/cancel": app.Load?.Cancel(); return new { ok = true };
            case "/api/config": return app.SaveConfig(body);
            case "/api/router/shot": return new { name = app.AddShot(body["data"] is JsonValue dv && dv.TryGetValue<string>(out var data) ? data : null) };
            case "/api/router/shot/delete": app.DelShot(body["name"] is JsonValue nm && nm.TryGetValue<string>(out var name) ? name : null); return new { ok = true };
            case "/api/compare": return app.Compare(body);
        }
        var ma = SessionActionRx.Match(path);
        if (ma.Success)
        {
            if (!int.TryParse(ma.Groups[1].Value, out int id)) throw new ApiException(Loc.T("err.session_not_found"), 404);
            app.DeleteOrLabel(id, ma.Groups[2].Value, body);
            return new { ok = true };
        }
        throw new ApiException(Loc.T("err.not_found"), 404);
    }
}
