using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>Continuous monitoring with limited retention (NET600.4).</summary>
public class ContinuousTests
{
    static async Task<int> Segment(App app, double endedHoursAgo, bool continuous = true, string? markKind = null, int samples = 50)
    {
        double end = Clock.Now() - endedHoursAgo * 3600;
        int id = app.Store.Create(new SessionHeader { Started = end - 3600, Ended = end, Meta = new SessionMeta { Continuous = continuous, Targets = Simulator.Targets.ToList() } });
        var w = app.Store.OpenWriter(id);
        for (int i = 0; i < samples; i++) w.Sample(end - 3600 + i, "ping:gateway", 2.0, true, "");
        if (markKind != null) w.Mark(end - 100, markKind, "");
        await w.CompleteAsync();
        return id;
    }

    static HashSet<int> Left(App app) => app.Store.List().Select(h => h.Id).ToHashSet();

    [Fact]
    public async Task OldSegmentsAreDeletedExceptTheOnesHoldingAMarkedLagAndExceptSessionsTheUserStarted()
    {
        var app = new App(Tmp.Dir());
        int old = await Segment(app, 60), oldLag = await Segment(app, 59, markKind: "lag"), oldAuto = await Segment(app, 58, markKind: "auto_lag"),
            manual = await Segment(app, 70, continuous: false), fresh = await Segment(app, 1);
        Assert.Equal(1, app.Continuous.Purge(48, 500));
        Assert.Equal(new HashSet<int> { oldLag, oldAuto, manual, fresh }, Left(app));
        Assert.DoesNotContain(old, Left(app));
    }

    [Fact]
    public async Task PastTheSizeLimitTheOldestUnprotectedSegmentsGoFirstAndAMarkedOneStays()
    {
        var app = new App(Tmp.Dir());
        int a = await Segment(app, 5, samples: 2000), b = await Segment(app, 4, markKind: "lag", samples: 2000), c = await Segment(app, 3, samples: 2000), d = await Segment(app, 2, samples: 2000);
        long one = app.Store.SizeOf(a);
        Assert.True(one > 1000);
        // room for about two segments (maxMb is whole megabytes: use the smallest limit and compare through the size actually left)
        Assert.Equal(0, app.Continuous.Purge(1000, 50));                                     // 50 MB: everything fits
        Assert.Equal(3, app.Continuous.Purge(1000, 0));                                      // nothing may stay but what is protected
        Assert.Equal(new HashSet<int> { b }, Left(app));
    }

    [Fact]
    public void TheSettingsAreStoredCheckedAndNeverChangedByAnEmptyField()
    {
        var app = new App(Tmp.Dir());
        var c = app.Config.Load();
        Assert.False(c.ContinuousEnabled);
        Assert.Equal((48, 500), (c.ContinuousKeepHours, c.ContinuousMaxMb));
        c = app.SaveConfig(JsonNode.Parse("{\"continuous_enabled\":true,\"continuous_keep_hours\":12,\"continuous_max_mb\":200}")!.AsObject());
        Assert.Equal((true, 12, 200), (c.ContinuousEnabled, c.ContinuousKeepHours, c.ContinuousMaxMb));
        c = app.SaveConfig(JsonNode.Parse("{\"continuous_keep_hours\":null,\"continuous_max_mb\":null}")!.AsObject());
        Assert.Equal((12, 200), (c.ContinuousKeepHours, c.ContinuousMaxMb));
        foreach (var bad in new[] { "{\"continuous_keep_hours\":0}", "{\"continuous_keep_hours\":1.5}", "{\"continuous_max_mb\":10}", "{\"continuous_enabled\":\"yes\"}" })
            Assert.Throws<ApiException>(() => app.SaveConfig(JsonNode.Parse(bad)!.AsObject()));
        Assert.Equal((true, 12, 200), (app.Config.Load().ContinuousEnabled, app.Config.Load().ContinuousKeepHours, app.Config.Load().ContinuousMaxMb));
    }

    [Fact]
    public async Task ASegmentStartsOnlyWhenSwitchedOnAndNotPausedAndItIsFlaggedAsContinuous()
    {
        var app = new App(Tmp.Dir());
        app.Rec.Pinger = (_, _) => Task.FromResult(new ProbeResult(true, 5.0, ""));
        await app.Continuous.TickAsync();
        Assert.False(app.Rec.Running);                                                       // off by default
        app.SaveConfig(JsonNode.Parse("{\"continuous_enabled\":true}")!.AsObject());
        await app.Continuous.SetPausedAsync(true);
        await app.Continuous.TickAsync();
        Assert.False(app.Rec.Running);                                                       // paused
        await app.Continuous.SetPausedAsync(false);
        await app.Continuous.TickAsync();
        Assert.True(app.Rec.Running);
        Assert.True(app.Continuous.Recording);
        Assert.True(app.Store.LoadHeader(app.Rec.Sid!.Value)!.Meta.Continuous);
        await app.Continuous.SetPausedAsync(true);                                           // pausing ends the running segment
        Assert.False(app.Rec.Running);
        Assert.False(app.Continuous.Recording);
    }

    [Fact]
    public async Task AUserSessionTakesTheRecorderFromARunningSegmentAndIsNotFlagged()
    {
        var app = new App(Tmp.Dir());
        app.Rec.Pinger = (_, _) => Task.FromResult(new ProbeResult(true, 5.0, ""));
        app.SaveConfig(JsonNode.Parse("{\"continuous_enabled\":true}")!.AsObject());
        await app.Continuous.TickAsync();
        int seg = app.Rec.Sid!.Value;
        await app.Continuous.YieldToManualAsync();
        int mine = app.StartSession(new JsonObject());
        Assert.NotEqual(seg, mine);
        Assert.False(app.Store.LoadHeader(mine)!.Meta.Continuous);
        await app.Continuous.TickAsync();                                                    // a session is running: no second segment
        Assert.Equal(mine, app.Rec.Sid);
        await app.StopSessionAsync();
    }
}
