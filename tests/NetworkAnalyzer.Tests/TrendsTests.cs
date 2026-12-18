using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>Trends by day and hour over the kept sessions (NET600.3).</summary>
public class TrendsTests
{
    const double Monday20h = 1704744000;   // 2024-01-08 20:00:00 UTC, a Monday

    static SessionData Data(Phase? phase = null)
    {
        var d = new SessionData { Id = 1, Started = Monday20h, Ended = Monday20h + 7200 };
        d.Meta.Targets = new() { new Target { Id = "gateway", Host = "10.0.0.1", Role = "gateway" }, new Target { Id = "cloudflare", Host = "1.1.1.1", Role = "internet" } };
        // 20:00-20:59: 100 probes each; 21:00-21:09: 10 probes each, the Internet one lossy
        foreach (var (id, baseMs) in new[] { ("gateway", 2.0), ("cloudflare", 20.0) })
        {
            var l = new List<Sample>();
            for (int i = 0; i < 100; i++) l.Add(new Sample(Monday20h + i * 30, baseMs, true, ""));
            for (int i = 0; i < 10; i++) l.Add(new Sample(Monday20h + 3600 + i, id == "cloudflare" && i < 5 ? null : baseMs, !(id == "cloudflare" && i < 5), id == "cloudflare" && i < 5 ? "timeout" : ""));
            d.Series[$"ping:{id}"] = l;
        }
        if (phase != null) d.Phases.Add(phase);
        return d;
    }

    [Fact]
    public void ASessionIsReducedToHourlyAggregatesPerTargetKind()
    {
        var a = Trends.Aggregate(Data(), TimeZoneInfo.Utc);
        var gw20 = Assert.Single(a, x => x.Role == "gw" && x.Hour == 20);
        Assert.Equal((1, 100, 0, 2.0), (gw20.Dow, gw20.N, gw20.Lost, gw20.Median));          // Monday = 1
        var inet21 = Assert.Single(a, x => x.Role == "inet" && x.Hour == 21);
        Assert.Equal((10, 5), (inet21.N, inet21.Lost));
        Assert.Equal(4, a.Count);                                                           // 2 hours × 2 kinds, nothing else
    }

    [Fact]
    public void ALoadTestPhaseIsLeftOut()
    {
        var a = Trends.Aggregate(Data(new Phase { Name = "download", T0 = Monday20h, T1 = Monday20h + 1800 }), TimeZoneInfo.Utc);
        Assert.True(Assert.Single(a, x => x.Role == "gw" && x.Hour == 20).N < 100);        // the saturated half hour does not count
    }

    [Fact]
    public async Task TheGridPoolsSessionsFiltersByLinkAndFlagsCellsWithTooFewProbes()
    {
        var store = new SessionStore(Tmp.Dir());
        foreach (var link in new[] { "wifi", "ethernet" })
        {
            var d = Data();
            int id = store.Create(new SessionHeader { Started = d.Started, Ended = d.Ended, Link = link, Meta = new SessionMeta { Targets = d.Targets } });
            var w = store.OpenWriter(id);
            foreach (var (name, l) in d.Series) foreach (var s in l) w.Sample(s.T, name, s.V, s.Ok, s.Info);
            await w.CompleteAsync();
        }
        var trends = new Trends();
        JsonNode Grid(string? link) => JsonNode.Parse(JsonSerializer.Serialize(trends.Grid(store, link), Json.Options))!;
        var all = Grid(null);
        Assert.Equal(2, (int)all["sessions"]!);
        Assert.Equal(new[] { "ethernet", "wifi" }, all["links"]!.AsArray().Select(x => (string)x!).ToArray());
        Assert.Equal(1, (int)Grid("wifi")["sessions"]!);
        // whatever the local time zone, the 100-probe hour holds 200 gateway probes over both sessions (enough), the 10-probe hour 20 (too few)
        var gw = all["cells"]!.AsArray().Select(c => c!["gw"]!).ToList();
        Assert.Contains(gw, s => (int)s["n"]! == 200 && (bool)s["enough"]!);
        Assert.Contains(gw, s => (int)s["n"]! == 20 && !(bool)s["enough"]!);
        Assert.Equal(0, (int)Grid("nothing")["sessions"]!);
    }
}
