using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkAnalyzer;
using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>Guided experiments: Wi-Fi/Ethernet and before/after comparisons (NET600.7).</summary>
public class ExperimentTests
{
    static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();
    static JsonNode Json_(object o) => JsonNode.Parse(JsonSerializer.Serialize(o, Json.Options))!;

    static Experiment Make(App app, int reps = 2) => app.CreateExperiment(Body($"{{\"name\":\"QoS test\",\"a_label\":\"QoS off\",\"b_label\":\"QoS on\",\"a_link\":\"ethernet\",\"b_link\":\"ethernet\",\"reps\":{reps}}}"));

    [Fact]
    public void StepsAlternateAThenBForEachRepetitionAndEndWhenAllAreStarted()
    {
        var e = new Experiment { Reps = 2 };
        var order = new List<string>();
        for (var n = e.Next(); n != null; n = e.Next()) { order.Add($"{n.Value.Variant}{n.Value.Rep}"); e.Runs.Add(new ExperimentRun { Variant = n.Value.Variant, Rep = n.Value.Rep, Session = order.Count }); }
        Assert.Equal(new[] { "a1", "b1", "a2", "b2" }, order);
    }

    [Fact]
    public void AnExperimentIsValidatedStoredAndNumbered()
    {
        var app = new App(Tmp.Dir());
        var e = Make(app);
        Assert.Equal(1, e.Id);
        Assert.Equal(2, Make(app, 3).Id);
        Assert.Equal(new[] { 2, 1 }, app.Experiments.List().Select(x => x.Id));
        Assert.Equal("QoS on", new App(app.Store.DataDir).Experiments.Get(1)!.B.Label);                      // it is on disk
        foreach (var bad in new[]
        {
            "{\"name\":\"\",\"a_label\":\"A\",\"b_label\":\"B\",\"reps\":3}",                                // no name
            "{\"name\":\"x\",\"a_label\":\"same\",\"b_label\":\"SAME\",\"reps\":3}",                         // two variants that cannot be told apart
            "{\"name\":\"x\",\"a_label\":\"A\",\"b_label\":\"B\",\"reps\":1}",                               // one repetition shows no spread
            "{\"name\":\"x\",\"a_label\":\"A\",\"b_label\":\"B\",\"reps\":6}",
            "{\"name\":\"x\",\"a_label\":\"A\",\"b_label\":\"B\",\"reps\":3,\"b_link\":\"satellite\"}",
        })
            Assert.Throws<ApiException>(() => app.CreateExperiment(Body(bad)));
        Assert.Equal(2, app.Experiments.List().Count);
    }

    [Fact]
    public void AStepCannotBeRecordedTwiceAndAnUnknownExperimentIs404()
    {
        var app = new App(Tmp.Dir());
        var e = Make(app);
        app.Experiments.AddRun(e.Id, "a", 1, 10);
        Assert.Equal(409, Assert.Throws<ApiException>(() => app.Experiments.AddRun(e.Id, "a", 1, 11)).Code);
        Assert.Equal(404, Assert.Throws<ApiException>(() => app.ExperimentState(99)).Code);
        Assert.Equal(("b", 1), app.Experiments.Get(e.Id)!.Next());
    }

    [Fact]
    public async Task TheStateShowsTheNextStepAndComparesTheVariantsOnceBothHaveAFinishedTest()
    {
        var app = new App(Tmp.Dir());
        var e = Make(app);
        int Session(double p95)
        {
            var d = Simulator.Make("healthy");
            int id = app.Store.Create(new SessionHeader { Started = d.Started, Ended = d.Ended, Meta = new SessionMeta { Targets = d.Targets, Metrics = new Metrics { InetP95 = p95, GwP95 = 3 } } });
            return id;
        }
        var s0 = Json_(app.ExperimentState(e.Id));
        Assert.Equal("a", (string)s0["step"]!["variant"]!);
        Assert.Equal(1, (int)s0["step"]!["rep"]!);
        Assert.Null(s0["compare"]);                                                                          // nothing finished yet

        app.Experiments.AddRun(e.Id, "a", 1, Session(20));
        app.Experiments.AddRun(e.Id, "b", 1, Session(60));
        app.Experiments.AddRun(e.Id, "a", 2, Session(22));
        var s1 = Json_(app.ExperimentState(e.Id));
        Assert.Equal(("b", 2), ((string)s1["step"]!["variant"]!, (int)s1["step"]!["rep"]!));
        var rows = s1["compare"]!["rows"]!.AsArray();
        Assert.NotEmpty(rows);
        Assert.Equal(2, (int)s1["compare"]!["n_a"]!);
        Assert.Equal(1, (int)s1["compare"]!["n_b"]!);
        var inet = rows.First(r => (double)r!["a"]! is > 20 and < 22 && (double)r["b"]! == 60)!;              // median of A = 21, B = 60
        Assert.Equal("indicative", (string)inet["verdict"]!);                                                // only one test of B: not a conclusion

        app.Experiments.AddRun(e.Id, "b", 2, Session(64));
        var done = Json_(app.ExperimentState(e.Id));
        Assert.Null(done["step"]);
        Assert.Equal("degradation", (string)done["compare"]!["rows"]!.AsArray().First(r => (double)r!["b"]! == 62)!["verdict"]!);   // B is slower and the gap exceeds the spread
        await Task.CompletedTask;
    }

    [Fact]
    public void AStepOnAnotherConnectionThanTheOneItNeedsIsRefusedBeforeAnythingStarts()
    {
        var app = new App(Tmp.Dir());
        var kind = app.GetEnv(true).Active?.Kind;
        var wrong = kind == "ethernet" ? "wifi" : "ethernet";                                                // whatever this machine uses, ask for the other one
        var e = app.CreateExperiment(Body($"{{\"name\":\"x\",\"a_label\":\"A\",\"b_label\":\"B\",\"a_link\":\"{wrong}\",\"b_link\":\"{wrong}\",\"reps\":2}}"));
        var ex = Assert.Throws<ApiException>(() => app.StartExperimentStep(Body($"{{\"id\":{e.Id},\"confirm\":true}}")));
        Assert.Equal(409, ex.Code);
        Assert.False(app.Rec.Running);
        Assert.Empty(app.Experiments.Get(e.Id)!.Runs);
    }
}
