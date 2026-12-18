using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>The traceroute that starts by itself when a target stays degraded (NET600.2).</summary>
public class AutoTraceTests
{
    static List<Sample> Ok(int n, double ms) => Enumerable.Range(0, n).Select(i => new Sample(i, ms, true, "")).ToList();

    [Fact]
    public void DegradedMeansHalfTheRecentProbesLostOrALatencyFarAboveTheBaseline()
    {
        Assert.False(Recorder.IsDegraded(Ok(5, 10)));                                                                     // not enough probes yet
        Assert.False(Recorder.IsDegraded(Ok(60, 10)));                                                                    // healthy
        var lossy = Ok(60, 10).Concat(Enumerable.Range(60, 3).Select(i => new Sample(i, null, false, "timeout"))).Concat(Ok(3, 10)).ToList();
        Assert.True(Recorder.IsDegraded(lossy));                                                                          // 3 of the last 6 lost
        var twoLost = Ok(60, 10).Concat(Enumerable.Range(60, 2).Select(i => new Sample(i, null, false, "timeout"))).Concat(Ok(4, 10)).ToList();
        Assert.False(Recorder.IsDegraded(twoLost));                                                                       // one lost probe in three is a blip
        Assert.True(Recorder.IsDegraded(Ok(60, 10).Concat(Ok(6, 200)).ToList()));                                         // 10 ms usual, 200 ms now
        Assert.False(Recorder.IsDegraded(Ok(60, 10).Concat(Ok(6, 40)).ToList()));                                        // 4x but only 30 ms more: not a lag
        Assert.False(Recorder.IsDegraded(Ok(10, 10).Concat(Ok(6, 200)).ToList()));                                       // no baseline yet, no loss: nothing to compare with
    }

    [Fact]
    public async Task ASessionWhoseTargetStopsAnsweringTracesOnceAndMarksItAsAutomatic()
    {
        var rec = new Recorder(new SessionStore(Tmp.Dir()))
        {
            Pinger = (_, _) => Task.FromResult(new ProbeResult(false, null, "timeout")),
            AutoTraceHoldS = 2, AutoTraceMinGapS = 1000, AutoTraceMax = 1,
        };
        rec.Start(new EnvInfo(), new List<Target> { new() { Id = "custom", Host = "127.0.0.1", Role = "custom" } }, 1);
        for (int i = 0; i < 40 && !rec.Status().Marks.Any(m => m.Kind == "auto_lag"); i++) await Task.Delay(500);
        await Task.Delay(4000);                                                                                           // the limits (gap, maximum) keep it at one
        var marks = rec.Status().Marks;
        await rec.StopAsync();
        Assert.Single(marks, m => m.Kind == "auto_lag");
        Assert.DoesNotContain(marks, m => m.Kind == "lag");                                                               // the user's own marks are not imitated
    }
}

/// <summary>The global "mark a lag" shortcut of the desktop window (NET600.1): its spelling and its place in config.json.
/// The registration itself (RegisterHotKey) needs Windows and a window: it is not covered here.</summary>
public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+L", Hotkey.Ctrl | Hotkey.Alt, 'L')]
    [InlineData("ctrl+alt+l", Hotkey.Ctrl | Hotkey.Alt, 'L')]
    [InlineData(" Shift + 5 ", Hotkey.Shift, '5')]
    [InlineData("Win+Control+Z", Hotkey.Win | Hotkey.Ctrl, 'Z')]
    [InlineData("Alt+F9", Hotkey.Alt, 0x78)]
    [InlineData("Ctrl+f24", Hotkey.Ctrl, 0x87)]
    public void AValidShortcutGivesItsModifiersAndKey(string text, uint modifiers, int key)
    {
        Assert.True(Hotkey.TryParse(text, out var m, out var vk));
        Assert.Equal((modifiers, (uint)key), (m, vk));
    }

    [Theory]
    [InlineData("")] [InlineData("   ")] [InlineData(null)]
    [InlineData("L")]                  // no modifier: it would steal the letter everywhere
    [InlineData("Ctrl+Alt")]           // no key
    [InlineData("Ctrl+A+B")]           // two keys
    [InlineData("Ctrl+F25")] [InlineData("Ctrl+F0")] [InlineData("Ctrl+Enter")] [InlineData("Ctrl+é")] [InlineData("Ctrl++")]
    public void ANonShortcutIsRefused(string? text) => Assert.False(Hotkey.TryParse(text, out _, out _));

    [Fact]
    public void TheSpellingIsNormalised()
    {
        Assert.Equal("Ctrl+Alt+L", Hotkey.Normalize("alt + CONTROL + l"));
        Assert.Equal("Ctrl+Shift+F9", Hotkey.Normalize("shift+ctrl+f9"));
        Assert.Null(Hotkey.Normalize("nonsense"));
    }

    [Fact]
    public void TheShortcutIsStoredInTheConfigDefaultsToCtrlAltLAndCanBeSwitchedOff()
    {
        var app = new App(Tmp.Dir());
        Assert.Equal("Ctrl+Alt+L", app.Config.Load().MarkHotkey);                                            // nothing saved yet
        Assert.Equal("Alt+F9", app.SaveConfig(JsonNode.Parse("{\"mark_hotkey\":\"alt+f9\"}")!.AsObject()).MarkHotkey);
        Assert.Equal("Alt+F9", new App(app.Store.DataDir).Config.Load().MarkHotkey);                           // it is in config.json
        Assert.Equal("", app.SaveConfig(JsonNode.Parse("{\"mark_hotkey\":\"\"}")!.AsObject()).MarkHotkey);    // empty = no shortcut
        Assert.Equal("", new App(app.Store.DataDir).Config.Load().MarkHotkey);
        var ex = Assert.Throws<ApiException>(() => app.SaveConfig(JsonNode.Parse("{\"mark_hotkey\":\"L\"}")!.AsObject()));
        Assert.Equal(400, ex.Code);
        Assert.Throws<ApiException>(() => app.SaveConfig(JsonNode.Parse("{\"mark_hotkey\":5}")!.AsObject()));
        Assert.Equal("", app.Config.Load().MarkHotkey);                                                       // a refused value changes nothing
    }
}
