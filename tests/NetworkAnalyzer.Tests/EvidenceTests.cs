using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>The short evidence file for the provider's support (NET600.5).</summary>
public class EvidenceTests
{
    static string Evidence(string scenario, Action<SessionData>? tweak = null, TimeZoneInfo? tz = null)
    {
        var d = Simulator.Make(scenario);
        tweak?.Invoke(d);
        return Report.EvidenceHtml(new[] { (d, Diagnose.Analyze(d, new AppConfig())) }, "1.2.3", tz ?? TimeZoneInfo.Utc);
    }

    [Fact]
    public void ItNamesTheTimeZoneTheConnectionTheIncidentsAndTheMethodAsHypotheses()
    {
        using var _ = Loc.Scope("en");
        var h = Evidence("isp");
        Assert.Contains("Evidence file for the internet provider", h);
        Assert.Contains("time zone UTC (UTC+00:00)", h);
        Assert.Contains("connection: ethernet", h);
        Assert.Contains("<b>hypotheses</b>", h);
        Assert.Contains("How it was measured", h);
        Assert.Contains("Incidents", h);
        Assert.Contains("Router versus Internet destinations", h);
        Assert.DoesNotContain("<svg", h);                                    // no charts to explain: the file stays short
    }

    [Fact]
    public void ARouterThatAnsweredWhileTheInternetLostPingsIsReadAsBeyondTheRouter_AndALossyRouterIsNot()
    {
        using var _ = Loc.Scope("en");
        Assert.Contains("fits a problem beyond the router", Evidence("isp"));
        Assert.DoesNotContain("fits a problem beyond the router", Evidence("wifi_unstable"));
        Assert.Contains("The router itself lost", Evidence("wifi_unstable"));
        Assert.Contains("No significant loss", Evidence("healthy"));
    }

    [Fact]
    public void OnlyTheTracesTakenDuringAnIncidentAreListedAndTheTimeFollowsTheZone()
    {
        using var _ = Loc.Scope("en");
        var incident = Diagnose.Analyze(Simulator.Make("isp"), new AppConfig()).Timeline.First(i => i.Type is "lag" or "episode").T;
        TraceRec Trace(double t, string ip) => new() { T = t, Target = "1.1.1.1", Data = new TraceResult { Hops = new() { new TraceHop { Hop = 1, Ip = ip, Rtts = { 3, 5 }, Sent = 3, Lost = 1 } } } };
        var h = Evidence("isp", d => { d.Traces.Add(Trace(incident + 10, "10.9.9.1")); d.Traces.Add(Trace(incident + 5000, "10.8.8.1")); });
        Assert.Contains("10.9.9.1", h);
        Assert.DoesNotContain("10.8.8.1", h);                                // far from any incident
        Assert.Contains("No route trace was taken during an incident.", Evidence("isp"));
        var plus5 = Evidence("isp", null, TimeZoneInfo.CreateCustomTimeZone("X", TimeSpan.FromHours(5), "X", "X"));
        Assert.Contains("(UTC+05:00)", plus5);
        Assert.NotEqual(Evidence("isp"), plus5);                            // the dated rows move with the zone
    }
}
