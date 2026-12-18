using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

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
