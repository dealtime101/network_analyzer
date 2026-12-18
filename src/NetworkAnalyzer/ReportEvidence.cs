using System.Text;

namespace NetworkAnalyzer;

public static partial class Report
{
    /// <summary>Few traces beyond this are shown per session: the file is meant to fit on one or two pages.</summary>
    const int EvidenceMaxTraces = 3;
    const double EvidenceTraceWindowS = 90;

    /// <summary>Short document for the provider's support, for one or several sessions: dated incidents with the time zone, router versus Internet,
    /// connection type, the route traces taken during an incident, and the method with its limits. Wording stays at hypothesis level.</summary>
    public static string EvidenceHtml(IReadOnlyList<(SessionData D, Analysis A)> sessions, string version = "", TimeZoneInfo? tz = null)
    {
        tz ??= TimeZoneInfo.Local;
        string Local(double t, string fmt) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)), tz).ToString(fmt, Inv);
        var off = tz.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds((long)(sessions.Count > 0 ? sessions[0].D.Started * 1000 : 0)));
        var o = new StringBuilder();
        o.Append($"<!doctype html><html lang='{Loc.Lang}'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1'><title>{E(T("ev.title"))}</title><style>{Css}</style></head><body>");
        o.Append($"<h1>{E(T("ev.title"))}</h1><p class='warn'>{T("ev.disclaimer")}</p>");
        o.Append("<p class='muted'>" + E(T("ev.tz", tz.Id, (off < TimeSpan.Zero ? "-" : "+") + off.ToString(@"hh\:mm"))) + (version.Length > 0 ? E(T("rep.version", version)) : "") + "</p>");
        foreach (var (d, a) in sessions)
        {
            var act = d.Meta.Env.Active;
            var conn = T("ev.conn", d.Link, act?.Name ?? "?", act?.Gw4 ?? act?.Gw6 ?? "?");
            o.Append($"<h2>{E(T("ev.session", d.Id, Local(d.Started, "yyyy-MM-dd HH:mm"), Local(d.EndOrLast, "yyyy-MM-dd HH:mm"), conn))}</h2>");

            var incidents = a.Timeline.Where(i => i.Type is "lag" or "episode").OrderBy(i => i.T).ToList();
            o.Append($"<h3>{E(T("ev.h.incidents"))}</h3>");
            if (incidents.Count == 0) o.Append($"<p>{E(T("ev.noincident"))}</p>");
            else
            {
                o.Append($"<table><tr><th>{E(T("ev.th.when"))}</th><th>{E(T("rep.th.type"))}</th><th>{E(T("ev.th.reading"))}</th></tr>");
                foreach (var i in incidents)
                {
                    var zone = i.Zone != null ? T("rep.zone." + i.Zone) : "";
                    var det = string.Concat(i.Details.Take(2).Select(x => $"<div>{E(x)}</div>")) + (i.Note.Length > 0 ? $"<div class='muted'>{E(i.Note)}</div>" : "");
                    o.Append($"<tr><td>{Local(i.T, "yyyy-MM-dd HH:mm:ss")}</td><td>{E(T("rep.type." + i.Type))}</td><td><b>{E(zone)}</b>{(i.ZoneText.Length > 0 ? $"<div class='muted'>{E(i.ZoneText)}</div>" : "")}{det}</td></tr>");
                }
                o.Append("</table>");
            }

            o.Append($"<h3>{E(T("ev.h.compare"))}</h3><table><tr><th>{E(T("ev.th.target"))}</th><th>{E(T("rep.th.requests"))}</th><th>{E(T("rep.th.loss"))}</th><th>{E(T("rep.th.median"))}</th><th>p95 ms</th></tr>");
            foreach (var t in a.Stats.Targets)
                o.Append(t.Stats is { } s
                    ? $"<tr><td>{E(t.Label)} — {E(t.Host)}</td><td class='n'>{s.N}</td><td class='n'>{s.LossPct.ToString("0.0", Loc.Fmt)}</td><td class='n'>{Num(s.Median, 1)}</td><td class='n'>{Num(s.P95, 1)}</td></tr>"
                    : $"<tr><td>{E(t.Label)} — {E(t.Host)}</td><td class='n' colspan='4'>—</td></tr>");
            o.Append("</table>");
            o.Append("<p>" + E(Comparison(a)) + "</p>");

            var traces = d.Traces.Where(tr => incidents.Any(i => Math.Abs(tr.T - i.T) <= EvidenceTraceWindowS)).OrderBy(tr => tr.T).Take(EvidenceMaxTraces).ToList();
            o.Append($"<h3>{E(T("ev.h.traces"))}</h3>");
            if (traces.Count == 0) o.Append($"<p>{E(T("ev.notraces"))}</p>");
            foreach (var tr in traces)
            {
                o.Append($"<p><b>{Local(tr.T, "yyyy-MM-dd HH:mm:ss")}</b> — {E(T("rep.trace_to", tr.Target))}</p>");
                if (tr.Data.Error != null) { o.Append($"<p>{E(T("trace.error." + tr.Data.Error))}</p>"); continue; }
                o.Append($"<table><tr><th>{E(T("rep.th.hop"))}</th><th>{E(T("rep.th.address"))}</th><th>{E(T("rep.th.median"))}</th><th>{E(T("rep.th.noreply"))}</th></tr>" +
                    string.Concat((tr.Data.Hops ?? new()).Select(h => $"<tr><td>{h.Hop}</td><td>{E(h.Ip ?? "*")}</td><td class='n'>{Num(Stats.Median(h.Rtts), 0)}</td><td>{h.Lost}/{h.Sent}</td></tr>")) + "</table>");
            }
        }
        o.Append($"<h2>{E(T("ev.h.method"))}</h2><p>{E(T("ev.method"))}</p><p class='muted'>{E(T("ev.limits"))}</p></body></html>");
        return o.ToString();
    }

    /// <summary>One sentence from the router and Internet loss of the session, worded as a hypothesis.</summary>
    static string Comparison(Analysis a)
    {
        double Loss(Func<TargetRow, bool> pick)
        {
            var l = a.Stats.Targets.Where(t => pick(t) && t.Stats != null && t.State != "no_response").Select(t => t.Stats!).ToList();
            int n = l.Sum(s => s.N);
            return n == 0 ? 0 : 100.0 * l.Sum(s => s.Lost) / n;
        }
        double gw = Loss(t => t.Role == "gateway"), inet = Loss(t => t.Role is "internet" or "internet6");
        string f(double x) => x.ToString("0.0", Loc.Fmt);
        if (gw >= 1) return T("ev.cmp.router_bad", f(gw));
        if (inet >= 1) return T("ev.cmp.router_ok", f(gw), f(inet));
        return T("ev.cmp.clean", f(gw), f(inet));
    }
}
