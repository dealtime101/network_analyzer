using System.Net;
using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>Test server for a saturation test between two PCs of the home network (NET600.8).</summary>
public class LanServerTests
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static async Task<(LanServer S, string Base, string Code)> Up(int capMb = 50, int minutes = 5)
    {
        var s = new LanServer();
        var st = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(await s.StartAsync(0, minutes, capMb), Json.Options))!;
        return (s, $"http://127.0.0.1:{(int)st["port"]!}", (string)st["code"]!);
    }

    static HttpRequestMessage Req(HttpMethod m, string url, string? code)
    {
        var r = new HttpRequestMessage(m, url);
        if (code != null) r.Headers.Add("X-Pair-Code", code);
        return r;
    }

    [Fact]
    public async Task OnlyARequestWithThePairingCodeIsAnswered()
    {
        var (s, url, code) = await Up();
        try
        {
            Assert.Matches(@"^\d{6}$", code);
            Assert.Equal(HttpStatusCode.Forbidden, (await Http.SendAsync(Req(HttpMethod.Get, url + "/__ping", null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Http.SendAsync(Req(HttpMethod.Get, url + "/__ping", code == "000000" ? "111111" : "000000"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Http.SendAsync(Req(HttpMethod.Get, url + "/__down?bytes=1000", null))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Http.SendAsync(Req(HttpMethod.Get, url + "/__ping", code))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Http.SendAsync(Req(HttpMethod.Get, url + "/etc/passwd", code))).StatusCode);   // only the load test paths exist
        }
        finally { await s.StopAsync(); }
    }

    [Fact]
    public async Task ADownloadHasTheAnnouncedSizeAndAnUploadIsDrained()
    {
        var (s, url, code) = await Up();
        try
        {
            var down = await Http.SendAsync(Req(HttpMethod.Get, url + "/__down?bytes=3000000", code));
            Assert.Equal(3_000_000, (await down.Content.ReadAsByteArrayAsync()).Length);
            var up = Req(HttpMethod.Post, url + "/__up", code);
            up.Content = new ByteArrayContent(new byte[2_000_000]);
            Assert.Equal(HttpStatusCode.OK, (await Http.SendAsync(up)).StatusCode);
            var st = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(s.Status(), Json.Options))!;
            Assert.True((double)st["used_mb"]! >= 5.0);                                                       // both directions count against the ceiling
        }
        finally { await s.StopAsync(); }
    }

    [Fact]
    public async Task TheVolumeCeilingEndsTheTransferAndRefusesTheNextOne()
    {
        var (s, url, code) = await Up(capMb: 1);
        try
        {
            var down = await Http.SendAsync(Req(HttpMethod.Get, url + "/__down?bytes=100000000", code), HttpCompletionOption.ResponseHeadersRead);
            long got = 0;
            try { got = (await down.Content.ReadAsByteArrayAsync()).Length; } catch (Exception e) when (e is HttpRequestException or IOException) { }   // cut short, never ended as if whole
            Assert.True(got < 100_000_000);
            Assert.Equal((HttpStatusCode)429, (await Http.SendAsync(Req(HttpMethod.Get, url + "/__down?bytes=1000", code))).StatusCode);
        }
        finally { await s.StopAsync(); }
    }

    [Fact]
    public async Task ItStopsOnRequestFreesThePortAndCannotBeStartedTwice()
    {
        var (s, url, code) = await Up();
        var ex = await Assert.ThrowsAsync<ApiException>(() => s.StartAsync(0, 5, 50));
        Assert.Equal(409, ex.Code);
        await s.StopAsync();
        Assert.False(s.Running);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Http.SendAsync(Req(HttpMethod.Get, url + "/__ping", code)));
        await s.StopAsync();                                                                                  // a second stop is harmless
        var again = await s.StartAsync(0, 5, 50);                                                             // and it can start again, with a new code
        Assert.True(s.Running);
        await s.StopAsync();
        Assert.NotNull(again);
    }

    [Fact]
    public async Task ASaturationTestRunsAgainstItWithTheCode()
    {
        var (s, url, code) = await Up(capMb: 100);
        try
        {
            var cfg = new LoadConfig
            {
                BaseUrl = url, PairCode = code, Streams = 2, CapDownMb = 20, CapUpMb = 10,
                Phases = new() { new() { Name = "idle", DurationS = 1 }, new() { Name = "download", DurationS = 3, Direction = "down" }, new() { Name = "recovery1", DurationS = 1 }, new() { Name = "upload", DurationS = 3, Direction = "up" } },
            };
            var lt = new LoadTest(new Recorder(new SessionStore(Tmp.Dir())), cfg);
            lt.Start();
            await lt.Task!.WaitAsync(TimeSpan.FromSeconds(40));
            Assert.Equal("done", lt.State);
            var res = lt.Status().Results;
            Assert.All(new[] { res[1], res[3] }, r => { Assert.True(r.Bytes > 0); Assert.True(r.Errors is null || r.Errors.Count == 0, string.Join(" | ", r.Errors ?? new())); });

            var wrong = new LoadTest(new Recorder(new SessionStore(Tmp.Dir())), new LoadConfig { BaseUrl = url, PairCode = "", Streams = 1, CapDownMb = 10, Phases = new() { new() { Name = "download", DurationS = 2, Direction = "down" } } });
            wrong.Start();
            await wrong.Task!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0L, wrong.Status().Results.Single().Bytes ?? 0);                                    // without the code nothing moves
        }
        finally { await s.StopAsync(); }
    }

    [Fact]
    public async Task TheAppChecksTheCodeTheConfirmationAndTheLimits()
    {
        var app = new App(Tmp.Dir());
        static JsonObject B(string j) => JsonNode.Parse(j)!.AsObject();
        Assert.Equal("123456", app.LoadCfg(B("{\"base_url\":\"http://192.168.1.20:8766\",\"pair_code\":\"123456\"}")).PairCode);
        Assert.Equal("", app.LoadCfg(B("{}")).PairCode);
        foreach (var bad in new[] { "12345", "1234567", "12345a", "12 456" })
            Assert.Throws<ApiException>(() => app.LoadCfg(B($"{{\"pair_code\":\"{bad}\"}}")));
        Assert.Equal(412, (await Assert.ThrowsAsync<ApiException>(() => app.StartLan(B("{}")))).Code);        // never on without an explicit yes
        Assert.Equal(412, (await Assert.ThrowsAsync<ApiException>(() => app.StartLan(B("{\"confirm\":false}")))).Code);
        foreach (var bad in new[] { "\"port\":80", "\"minutes\":120", "\"cap_mb\":100000", "\"minutes\":2.5" })
            await Assert.ThrowsAsync<ApiException>(() => app.StartLan(B($"{{\"confirm\":true,{bad}}}")));
        Assert.False(app.Lan.Running);
    }
}
