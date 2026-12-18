using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetworkAnalyzer;

/// <summary>The one masking step shared by the HTML report, the CSV and the JSON export (and the evidence file): addresses, network names, device names and the
/// free texts of the session are replaced by stable pseudonyms ("Host A" is the same address everywhere in the output, so a traceroute stays readable).
/// It works on the finished text, so no export can forget a field, and the same text is what the preview shows. The well-known public targets
/// (1.1.1.1, 8.8.8.8, 9.9.9.9) are not personal and stay. Screenshots are never part of an anonymised export (the callers pass none).</summary>
public sealed partial class Anonymizer
{
    static readonly HashSet<string> Public = Recorder.InternetTargets.Select(t => t.Host).Append("2606:4700:4700::1111").ToHashSet(StringComparer.OrdinalIgnoreCase);
    readonly List<(string From, string To)> exact = new();
    readonly Dictionary<string, string> hosts = new(StringComparer.OrdinalIgnoreCase);
    int nets, devices;

    public static string Letters(int i) { var s = ""; for (i++; i > 0; i = (i - 1) / 26) s = (char)('A' + (i - 1) % 26) + s; return s; }

    string HostName(string h)
    {
        if (!hosts.TryGetValue(h, out var p)) hosts[h] = p = Loc.T("anon.host", Letters(hosts.Count));
        return p;
    }

    /// <summary>Registers a value (any spelling in HTML or JSON too) to be replaced by <paramref name="to"/>. Very short values are ignored: they would damage ordinary words.</summary>
    void Add(string? value, string to)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 3 || Public.Contains(value)) return;
        foreach (var v in new[] { value, WebUtility.HtmlEncode(value), JsonSerializer.Serialize(value)[1..^1] }.Distinct())
            if (!exact.Any(e => e.From == v)) exact.Add((v, to));
    }

    void AddHost(string? h) { if (!string.IsNullOrWhiteSpace(h) && !Public.Contains(h)) Add(h, HostName(h)); }

    public static Anonymizer For(IEnumerable<SessionData> sessions, AppConfig? cfg = null)
    {
        var a = new Anonymizer();
        foreach (var d in sessions)
        {
            foreach (var tg in d.Targets) a.AddHost(tg.Host);                                          // the gateway, then the personal destination
            foreach (var i in d.Meta.Env.Interfaces.Append(d.Meta.Env.Active).Where(i => i != null))
            {
                foreach (var ip in i!.Ipv4.Concat(i.Ipv6).Concat(i.Dns).Append(i.Gw4).Append(i.Gw6)) a.AddHost(ip);
            }
            foreach (var tr in d.Traces)
            {
                a.AddHost(tr.Target);
                foreach (var h in tr.Data.Hops ?? new()) a.AddHost(h.Ip);
            }
            var w = d.Meta.Wifi;
            if (w != null) { a.Add(w.Ssid, Loc.T("anon.net", ++a.nets)); a.Add(w.Bssid, Loc.T("anon.device", ++a.devices)); }
            a.Add(d.Label, Loc.T("anon.removed"));
            foreach (var m in d.Marks.Where(m => m.Kind == "lag")) a.Add(m.Note, Loc.T("anon.removed"));
            var r = d.Meta.CfgSnapshot?.Router ?? cfg?.Router;
            if (r != null)
            {
                foreach (var s in new[] { r.Model, r.HwVersion, r.Firmware }) a.Add(s, Loc.T("anon.removed"));
                foreach (var p in r.PriorityDevices) a.Add(p.Name, Loc.T("anon.device", ++a.devices));
                foreach (var b in r.BandwidthRules) a.Add(b.Name, Loc.T("anon.device", ++a.devices));
            }
        }
        return a;
    }

    [GeneratedRegex(@"(?<![0-9A-Fa-f:-])(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f:-])")] private static partial Regex MacRx();
    [GeneratedRegex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])")] private static partial Regex Ipv4Rx();
    [GeneratedRegex(@"(?<![\w:])(?:[0-9A-Fa-f]{0,4}:){3,7}[0-9A-Fa-f]{0,4}(?![\w:])")] private static partial Regex Ipv6Rx();

    public string Apply(string text)
    {
        foreach (var (from, to) in exact.OrderByDescending(e => e.From.Length)) text = text.Replace(from, to, StringComparison.OrdinalIgnoreCase);
        // whatever the session did not declare (a hop seen in a text, a neighbour's MAC): by shape
        text = MacRx().Replace(text, _ => Loc.T("anon.device", ++devices));
        text = Ipv4Rx().Replace(text, m => Public.Contains(m.Value) ? m.Value : HostName(m.Value));
        text = Ipv6Rx().Replace(text, m => m.Value.Count(c => c == ':') < 3 || Public.Contains(m.Value) ? m.Value : HostName(m.Value));
        return text;
    }
}
