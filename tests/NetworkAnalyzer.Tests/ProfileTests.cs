using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>Monitoring profiles by game or usage (NET600.9).</summary>
public class ProfileTests
{
    static JsonObject B(string j) => JsonNode.Parse(j)!.AsObject();

    static App NewApp()
    {
        var app = new App(Tmp.Dir());
        app.Rec.Pinger = (_, _) => Task.FromResult(new ProbeResult(true, 5.0, ""));
        return app;
    }

    const string Game = "{\"profiles\":[{\"name\":\"Valorant\",\"custom\":\"192.0.2.10:7000\",\"minutes\":30,\"label\":\"Soirée jeu\",\"link\":\"ethernet\"},{\"name\":\"Visio\",\"minutes\":10}]}";

    [Fact]
    public void ProfilesAreSavedAndValidatedAsAWhole()
    {
        var app = NewApp();
        var cfg = app.SaveConfig(B(Game));
        Assert.Equal(new[] { "Valorant", "Visio" }, cfg.Profiles.Select(p => p.Name));
        Assert.Equal(("192.0.2.10:7000", 30, "ethernet"), (cfg.Profiles[0].Custom, cfg.Profiles[0].Minutes, cfg.Profiles[0].Link));
        Assert.Equal("auto", cfg.Profiles[1].Link);                                                          // what is left out gets its default
        Assert.Equal(2, new ConfigStore(app.Store.DataDir).Load().Profiles.Count);                           // and it is on disk
        foreach (var bad in new[]
        {
            "[{\"name\":\"\"}]", "[{\"name\":\"a\",\"minutes\":0}]", "[{\"name\":\"a\",\"minutes\":181}]", "[{\"name\":\"a\",\"minutes\":2.5}]",
            "[{\"name\":\"a\",\"link\":\"satellite\"}]", "[{\"name\":\"a\"},{\"name\":\"A\"}]",                // the same name in another case is the same name
            "[{\"name\":\"a\",\"custom\":\"[::1\"}]", "{\"name\":\"a\"}",
            "[{\"name\":\"" + new string('x', 31) + "\"}]",
        })
            Assert.Throws<ApiException>(() => app.SaveConfig(B("{\"profiles\":" + bad + "}")));
        Assert.Equal(2, app.Config.Load().Profiles.Count);                                                   // a refused list changes nothing
        Assert.Throws<ApiException>(() => app.SaveConfig(B("{\"profiles\":[" + string.Join(",", Enumerable.Range(0, 21).Select(i => $"{{\"name\":\"p{i}\"}}")) + "]}")));
        Assert.Empty(app.SaveConfig(B("{\"profiles\":[]}")).Profiles);
    }

    [Fact]
    public async Task ASessionStartedFromAProfileUsesItsValuesAndKeepsACopy()
    {
        var app = NewApp();
        app.SaveConfig(B(Game));
        int sid = app.StartSession(B("{\"profile\":\"Valorant\"}"));
        var h = app.Store.LoadHeader(sid)!;
        Assert.Equal("Soirée jeu", h.Label);
        Assert.Equal("ethernet", h.Link);
        Assert.Equal(30 * 60, h.PlannedS);
        Assert.Contains(h.Meta.Targets, t => t.Id == "custom" && t.Host == "192.0.2.10");
        Assert.Equal("Valorant", h.Meta.Profile!.Name);
        await app.StopSessionAsync();

        // editing or deleting the profile afterwards leaves the history as it was
        app.SaveConfig(B("{\"profiles\":[{\"name\":\"Valorant\",\"minutes\":5,\"label\":\"autre\"}]}"));
        var kept = app.Store.LoadHeader(sid)!.Meta.Profile!;
        Assert.Equal((30, "Soirée jeu", "192.0.2.10:7000"), (kept.Minutes, kept.Label, kept.Custom));
        app.SaveConfig(B("{\"profiles\":[]}"));
        Assert.Equal("Valorant", app.Sessions().Single(s => s.Id == sid).Profile);
    }

    [Fact]
    public async Task ARequestValueBeatsTheProfileAndWithoutALabelTheNameIsUsed()
    {
        var app = NewApp();
        app.SaveConfig(B(Game));
        int sid = app.StartSession(B("{\"profile\":\"Visio\",\"minutes\":20,\"label\":\"Réunion\"}"));
        var h = app.Store.LoadHeader(sid)!;
        Assert.Equal(("Réunion", 20 * 60), (h.Label, h.PlannedS));
        Assert.Equal(20, h.Meta.Profile!.Minutes);                                                           // the copy holds what was used
        await app.StopSessionAsync();
        int again = app.StartSession(B("{\"profile\":\"Visio\"}"));
        Assert.Equal("Visio", app.Store.LoadHeader(again)!.Label);                                           // a profile without a label names the session after itself
        await app.StopSessionAsync();
        Assert.Null(app.Store.LoadHeader(app.StartSession(B("{}")))!.Meta.Profile);                          // no profile, no copy
        await app.StopSessionAsync();
    }

    [Fact]
    public void AnUnknownProfileIsRefusedAndNothingStarts()
    {
        var app = NewApp();
        Assert.Equal(404, Assert.Throws<ApiException>(() => app.StartSession(B("{\"profile\":\"nope\"}"))).Code);
        Assert.False(app.Rec.Running);
    }
}
