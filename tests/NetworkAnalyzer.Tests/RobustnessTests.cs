using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>Malformed or hostile input that must be answered, not crash or hang (audit 600, robustness axis).</summary>
public class RobustnessTests
{
    [Fact]
    public void ADnsErrorWithoutQuestionSectionIsTheAnswerNotATimeout()   // NET600.74
    {
        // header only: id 0x1234, QR + RCODE 5 (REFUSED), QDCOUNT 0, no records
        byte[] data = { 0x12, 0x34, 0x80, 0x05, 0, 0, 0, 0, 0, 0, 0, 0 };
        var r = Probes.ParseDnsReply(data, 0x1234, new byte[20]);
        Assert.NotNull(r);
        Assert.Equal((5, 0, false), r!.Value);
        Assert.Null(Probes.ParseDnsReply(data, 0x4321, new byte[20]));   // another id is still not ours
    }

    [Fact]
    public void AnInvalidUnicodeEscapeOnThePortIsNotANetworkAnalyzerAndDoesNotThrow()   // NET600.87
    {
        Assert.False(Launcher.IsNetworkAnalyzer("{\"app\":\"\\ud800\"}"));
        Assert.True(Launcher.IsNetworkAnalyzer("{\"app\":\"NetworkAnalyzer\"}"));
    }

    [Fact]
    public void NullListsAndUnitFromAHandEditedConfigBecomeEmptyOnes()   // NET600.85
    {
        var r = new RouterConfig { PriorityDevices = null!, BandwidthRules = null!, Screenshots = null!, Unit = null!, QosType = null! };
        r.Normalize();
        Assert.Empty(r.PriorityDevices);
        Assert.Empty(r.BandwidthRules);
        Assert.Empty(r.Screenshots);
        Assert.Equal("Mbps", r.Unit);
        Assert.Equal("unknown", r.QosType);
    }

    [Fact]
    public void AnUnknownSimulatedEventKindIsRefused()   // NET600.119
    {
        Assert.Throws<ArgumentException>(() => Simulator.Make("healthy", 7, p => p.Events.Add(new("gw_los", 10, 20))));
    }
}
