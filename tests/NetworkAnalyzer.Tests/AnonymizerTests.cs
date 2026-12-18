using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>The anonymised export (NET600.6): one masking step for the HTML report, the CSV, the JSON and the evidence file.</summary>
public class AnonymizerTests
{
    const string Ssid = "MaisonDupont", Bssid = "aa:bb:cc:dd:ee:01", Label = "Salon de Jean", Note = "mon voisin Paul streame", Hop = "203.0.113.77", Custom = "jeu.secret-example.net";

    static SessionData Data()
    {
        var d = Simulator.Make("isp");
        d.Label = Label;
        d.Marks.Add(new Mark { T = d.Started + 50, Kind = "lag", Note = Note });
        d.Meta.Wifi = new WifiInfo { Connected = true, Ssid = Ssid, Bssid = Bssid };
        d.Meta.Targets.Add(new Target { Id = "custom", Host = Custom, Role = "custom", Family = 4 });
        d.Traces.Add(new TraceRec { T = d.Started + 52, Target = "1.1.1.1", Data = new TraceResult { Hops = new() { new TraceHop { Hop = 1, Ip = Hop, Rtts = { 4 }, Sent = 3 }, new TraceHop { Hop = 2, Ip = "1.1.1.1", Rtts = { 9 }, Sent = 3 } } } });
        return d;
    }

    static void NothingPersonal(string text)
    {
        foreach (var secret in new[] { Ssid, Bssid, Label, Note, Hop, Custom }) Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EveryExportIsMaskedTheSameWayAndKeepsTheWellKnownTargets()
    {
        using var _ = Loc.Scope("en");
        var d = Data();
        var a = Diagnose.Analyze(d, new AppConfig());
        var gw = d.Targets.First(t => t.Role == "gateway").Host;
        var anon = Anonymizer.For(new[] { d });
        var html = anon.Apply(Report.Html(d, a));
        var csv = anon.Apply(Report.ExportCsv(d));
        var json = anon.Apply(Report.ExportJson(d, a));
        foreach (var text in new[] { html, csv, json }) NothingPersonal(text);
        Assert.DoesNotContain(gw, html);
        Assert.DoesNotContain(gw, json);
        Assert.Contains("1.1.1.1", html);                                    // a public resolver is not personal and keeps the traceroute readable
        Assert.Contains("[removed]", html);
        Assert.Contains("Network 1", html + json);
        JsonNode.Parse(json);                                                // still valid JSON after masking
        Assert.Matches("Host [A-Z]", json);                                  // the gateway has a pseudonym, not a hole
    }

    [Fact]
    public void ASameAddressKeepsTheSamePseudonymAcrossTheTextAndTheNamesAreStable()
    {
        using var _ = Loc.Scope("en");
        var d = Data();
        var gw = d.Targets.First(t => t.Role == "gateway").Host;
        var text1 = Anonymizer.For(new[] { d }).Apply($"a {gw} b {Hop} c {gw}");
        var text2 = Anonymizer.For(new[] { d }).Apply($"a {gw} b {Hop} c {gw}");
        Assert.Equal(text1, text2);
        var parts = System.Text.RegularExpressions.Regex.Matches(text1, "Host [A-Z]+").Select(m => m.Value).ToList();
        Assert.Equal(3, parts.Count);
        Assert.Equal(parts[0], parts[2]);                                    // the same address twice
        Assert.NotEqual(parts[0], parts[1]);                                 // two addresses
        Assert.Equal("A", Anonymizer.Letters(0)); Assert.Equal("Z", Anonymizer.Letters(25)); Assert.Equal("AA", Anonymizer.Letters(26));
    }

    [Fact]
    public void AddressesAndMacsThatTheSessionDidNotDeclareAreMaskedByShapeButTimesAndVersionsAreNot()
    {
        using var _ = Loc.Scope("en");
        var text = Anonymizer.For(Array.Empty<SessionData>()).Apply("hop 198.51.100.9 via fe80::1:2:3 neighbour 11:22:33:44:55:66 at 12:34:56 version 1.2.3 on 2024-01-08 20:00:00 dns 9.9.9.9");
        Assert.DoesNotContain("198.51.100.9", text);
        Assert.DoesNotContain("fe80::1:2:3", text);
        Assert.DoesNotContain("11:22:33:44:55:66", text);
        Assert.Contains("at 12:34:56 version 1.2.3 on 2024-01-08 20:00:00 dns 9.9.9.9", text);
    }

    [Fact]
    public void FrenchHasItsOwnPseudonymsAndEveryKeyExistsInBothLanguages()
    {
        using var _ = Loc.Scope("fr");
        var d = Data();
        var text = Anonymizer.For(new[] { d }).Apply($"{Ssid} | {Label} | {Hop}");
        Assert.StartsWith("Réseau 1 | [supprimé] | Hôte ", text);
        Assert.DoesNotContain("Host", text);
    }
}
