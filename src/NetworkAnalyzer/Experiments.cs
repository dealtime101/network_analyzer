using System.Text.Json;

namespace NetworkAnalyzer;

/// <summary>One variant of an experiment: what the user calls it ("Wi-Fi", "QoS on") and the connection the test must run on.</summary>
public sealed class ExperimentVariant
{
    public string Label { get; set; } = "";
    /// <summary>auto | wifi | ethernet: when not auto, the step refuses to start on another active connection.</summary>
    public string Link { get; set; } = "auto";
}

public sealed class ExperimentRun
{
    public string Variant { get; set; } = "a";   // a | b
    public int Rep { get; set; }
    public int Session { get; set; }
}

/// <summary>Links the sessions of a guided comparison to a variant and a repetition number, so that the user never has to type the same label twice
/// or remember which test comes next. Steps alternate A1, B1, A2, B2, ... : a slow drift of the line over the evening then hits both variants.</summary>
public sealed class Experiment
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public double Created { get; set; }
    public int Reps { get; set; } = 3;
    public ExperimentVariant A { get; set; } = new();
    public ExperimentVariant B { get; set; } = new();
    public List<ExperimentRun> Runs { get; set; } = new();

    /// <summary>The next step to run, or null when every repetition of both variants has been started.</summary>
    public (string Variant, int Rep)? Next()
    {
        for (int rep = 1; rep <= Reps; rep++)
            foreach (var v in new[] { "a", "b" })
                if (!Runs.Any(r => r.Variant == v && r.Rep == rep)) return (v, rep);
        return null;
    }

    public ExperimentVariant Variant(string v) => v == "a" ? A : B;
}

public sealed class ExperimentStore
{
    public const int MaxExperiments = 50;
    readonly string path;
    readonly object gate = new();

    public ExperimentStore(string dataDir) => path = Path.Combine(dataDir, "experiments.json");

    List<Experiment> Read()
    {
        try { return File.Exists(path) ? Json.From<List<Experiment>>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception e) when (e is IOException or JsonException) { Console.Error.WriteLine($"[experiments] unreadable, starting empty: {e.Message}"); return new(); }
    }

    void Write(List<Experiment> l) => DurableFile.WriteAllText(path, JsonSerializer.Serialize(l, Json.Storage));

    public List<Experiment> List() { lock (gate) return Read().OrderByDescending(e => e.Id).ToList(); }
    public Experiment? Get(int id) { lock (gate) return Read().FirstOrDefault(e => e.Id == id); }

    public Experiment Create(Experiment e)
    {
        lock (gate)
        {
            var l = Read();
            if (l.Count >= MaxExperiments) throw new ApiException(Loc.T("err.too_many_experiments", MaxExperiments));
            e.Id = l.Select(x => x.Id).DefaultIfEmpty(0).Max() + 1;
            e.Created = Clock.Now();
            l.Add(e);
            Write(l);
            return e;
        }
    }

    /// <summary>Records that a step was started with this session. Refuses a step that is already recorded (a double click must not count twice).</summary>
    public Experiment AddRun(int id, string variant, int rep, int session)
    {
        lock (gate)
        {
            var l = Read();
            var e = l.FirstOrDefault(x => x.Id == id) ?? throw new ApiException(Loc.T("err.experiment_not_found"), 404);
            if (e.Runs.Any(r => r.Variant == variant && r.Rep == rep)) throw new ApiException(Loc.T("err.step_done"), 409);
            e.Runs.Add(new ExperimentRun { Variant = variant, Rep = rep, Session = session });
            Write(l);
            return e;
        }
    }

    public void Delete(int id) { lock (gate) { var l = Read(); if (l.RemoveAll(x => x.Id == id) > 0) Write(l); } }
}
