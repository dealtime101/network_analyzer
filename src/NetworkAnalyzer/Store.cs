using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace NetworkAnalyzer;

/// <summary>Header of a session (what <c>&lt;id&gt;.meta.json</c> holds).</summary>
public sealed class SessionHeader
{
    public int Id { get; set; }
    public double Started { get; set; }
    public double? Ended { get; set; }
    public string Label { get; set; } = "";
    public string Link { get; set; } = "auto";
    public int PlannedS { get; set; }
    public SessionMeta Meta { get; set; } = new();
}

/// <summary>
/// Local storage, nothing leaves the machine. One session = two files in the data folder:
/// <c>sessions/&lt;id&gt;.meta.json</c> (header, rewritten rarely) and <c>sessions/&lt;id&gt;.jsonl</c> (one JSON array per line, appended):
/// ["s", t, series, value|null, ok(0/1), info] · ["m", t, kind, note] · ["p", name, t0, t1, {meta}] · ["tr", t, target, {result}].
/// Series: ping:&lt;target&gt;, dns:sys_hit|sys_miss|ref_miss, net:down_bps|up_bps, wifi:signal|rx|tx, load:down_bps|up_bps.
/// </summary>
public sealed class SessionStore
{
    readonly string dir;
    readonly object idLock = new();

    public string DataDir { get; }

    public static string DefaultDataDir()
    {
        var d = Environment.GetEnvironmentVariable("NA_DATA");
        if (string.IsNullOrEmpty(d))
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            d = Path.Combine(baseDir, "NetworkAnalyzer");
        }
        return d;
    }

    public SessionStore(string? dataDir = null)
    {
        DataDir = dataDir ?? DefaultDataDir();
        dir = Path.Combine(DataDir, "sessions");
        Directory.CreateDirectory(dir);
        // leftovers of an import that was killed (or whose cleanup failed): a day old is no import in progress
        try
        {
            foreach (var f in Directory.GetFiles(dir, "import-*.tmp"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)) File.Delete(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    string MetaPath(int id) => Path.Combine(dir, $"{id}.meta.json");
    string LinesPath(int id) => Path.Combine(dir, $"{id}.jsonl");

    public int Create(SessionHeader h)
    {
        lock (idLock)
        {
            // never below what was handed out before, even if that session was deleted (an export or a link may still name it)
            var counter = Path.Combine(dir, "last_id.txt");
            int last = 0;
            try { if (!int.TryParse(File.ReadAllText(counter).Trim(), out last)) last = 0; } catch (IOException) { }
            int id = Math.Max(last, Directory.EnumerateFiles(dir, "*.meta.json").Select(f => int.TryParse(Path.GetFileName(f).Split('.')[0], out var n) ? n : 0).DefaultIfEmpty(0).Max()) + 1;
            for (int attempt = 0; ; attempt++)  // reserve it atomically: another process on the same folder cannot get the same number
            {
                try
                {
                    // both files are created, never opened for writing over an old one: an id whose measurements exist is taken even without its header
                    using (new FileStream(LinesPath(id), FileMode.CreateNew, FileAccess.Write)) { }
                    try { using (new FileStream(MetaPath(id), FileMode.CreateNew, FileAccess.Write)) { } }
                    catch (IOException) { File.Delete(LinesPath(id)); throw; }   // we created the empty lines file just now: give it back
                    break;
                }
                // only a collision (one of the two files exists) means "take the next number"; any other I/O error (folder gone, disk refusing) is the real
                // problem and comes out, instead of spinning forever with the lock held. A bounded number of tries covers a busy folder shared with another process.
                catch (IOException) when (attempt < 1000 && (File.Exists(LinesPath(id)) || File.Exists(MetaPath(id)))) { id++; }
            }
            h.Id = id;
            File.WriteAllText(counter, id.ToString(CultureInfo.InvariantCulture));
            SaveHeader(h);
            return h.Id;
        }
    }

    public void SaveHeader(SessionHeader h)
    {
        DurableFile.WriteAllText(MetaPath(h.Id), JsonSerializer.Serialize(h, Json.Storage));
    }

    public SessionHeader? LoadHeader(int id)
    {
        try { return Json.From<SessionHeader>(File.ReadAllText(MetaPath(id))) ?? Recovered(id); }   // "null" or an empty object-less file is as unreadable as a broken one
        catch (Exception e) when (e is IOException or JsonException) { return Recovered(id); }
    }

    /// <summary>A header that cannot be read (killed during Create, damaged file) must not make the session vanish while its measurements are intact:
    /// a stand-in is rebuilt from the journal's file times, labelled as such, so the session stays listed, openable and deletable. Null when there is no journal.</summary>
    SessionHeader? Recovered(int id)
    {
        var lines = LinesPath(id);
        if (!File.Exists(lines)) return null;
        Console.Error.WriteLine($"[store] header of session {id} is unreadable: listed with a stand-in rebuilt from {lines}");
        double Unix(DateTime utc) => new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds() / 1000.0;
        return new SessionHeader { Id = id, Started = Unix(File.GetCreationTimeUtc(lines)), Ended = Unix(File.GetLastWriteTimeUtc(lines)), Label = Loc.T("session.recovered") };
    }

    public List<SessionHeader> List()
    {
        var res = new List<SessionHeader>();
        foreach (var f in Directory.EnumerateFiles(dir, "*.meta.json"))
        {
            if (!int.TryParse(Path.GetFileName(f).Split('.')[0], out var id)) continue;
            var h = LoadHeader(id);
            if (h != null) res.Add(h);
        }
        return res.OrderByDescending(h => h.Id).ToList();
    }

    /// <summary>Bytes the session takes on disk (journal and header).</summary>
    public long SizeOf(int id)
    {
        long n = 0;
        foreach (var p in new[] { LinesPath(id), MetaPath(id) }) { try { if (File.Exists(p)) n += new FileInfo(p).Length; } catch (IOException) { } }
        return n;
    }

    public void Delete(int id)
    {
        // measurements first, header last: if the journal is locked the delete throws with the session still listed, and can be retried
        foreach (var p in new[] { LinesPath(id), MetaPath(id) }) if (File.Exists(p)) File.Delete(p);
    }

    public SessionData? Load(int id)
    {
        var h = LoadHeader(id);
        if (h is null) return null;
        var d = new SessionData { Id = h.Id, Started = h.Started, Ended = h.Ended, Label = h.Label, Link = h.Link, PlannedS = h.PlannedS, Meta = h.Meta };
        var path = LinesPath(id);
        if (!File.Exists(path)) return d;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line;
        bool brokenJson = false;   // the previous line did not parse: damage if more follows, a line still being written if it was the last
        while ((line = sr.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            if (brokenJson) { d.SkippedLines++; brokenJson = false; }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var a = doc.RootElement;
                switch (a[0].GetString())
                {
                    case "s":
                    {
                        var name = a[2].GetString()!;
                        if (!d.Series.TryGetValue(name, out var list)) d.Series[name] = list = new List<Sample>();
                        double? v = a[3].ValueKind == JsonValueKind.Null ? null : a[3].GetDouble();
                        list.Add(new Sample(a[1].GetDouble(), v, a[4].GetInt32() != 0, a[5].GetString() ?? ""));
                        break;
                    }
                    case "m": d.Marks.Add(new Mark { T = a[1].GetDouble(), Kind = a[2].GetString()!, Note = a[3].GetString() ?? "" }); break;
                    case "p": d.Phases.Add(new Phase { Name = a[1].GetString()!, T0 = a[2].GetDouble(), T1 = a[3].GetDouble(), Meta = Json.From<PhaseMeta>(a[4].GetRawText()) ?? new() }); break;
                    case "tr": d.Traces.Add(new TraceRec { T = a[1].GetDouble(), Target = a[2].GetString()!, Data = Json.From<TraceResult>(a[3].GetRawText()) ?? new() }); break;
                }
            }
            // a line still being written (JsonException) or valid JSON of the wrong shape (too short, wrong type, not an array):
            // skip that line, never lose the whole session over it
            catch (JsonException) { brokenJson = true; }
            catch (Exception e) when (e is InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException or FormatException or OverflowException or ArgumentException) { d.SkippedLines++; }
        }
        foreach (var l in d.Series.Values) l.Sort((x, y) => x.T.CompareTo(y.T));
        d.Marks.Sort((x, y) => x.T.CompareTo(y.T));
        d.Phases.Sort((x, y) => x.T0.CompareTo(y.T0));
        d.Traces.Sort((x, y) => x.T.CompareTo(y.T));
        return d;
    }

    /// <summary>How many lines a session writer may hold waiting for the disk (about 20 MB at 200,000 lines).</summary>
    public int WriterCapacity { get; set; } = SessionWriter.DefaultCapacity;

    public SessionWriter OpenWriter(int id) => new(LinesPath(id), WriterCapacity);

    /// <summary>Writes a whole session at once (import, simulations, tests). Returns its new id.</summary>
    public int SaveComplete(SessionData d)
    {
        var h = new SessionHeader { Started = d.Started, Ended = d.Ended, Label = d.Label, Link = d.Link, PlannedS = d.PlannedS, Meta = d.Meta };
        // record by record into a temporary file, then taken over as the session's file: no copy of the whole journal in memory, and a
        // serialisation failure leaves nothing behind but the temporary file, which is removed here (no id taken, nothing listed)
        var tmp = Path.Combine(dir, $"import-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
            {
                w.NewLine = "\n";
                foreach (var (name, list) in d.Series)
                    foreach (var s in list)
                        w.WriteLine(JsonSerializer.Serialize(new object?[] { "s", s.T, name, s.V is { } v && double.IsFinite(v) ? v : (double?)null, s.Ok ? 1 : 0, s.Info }));  // as SessionWriter.Sample: NaN/Infinity become null
                foreach (var m in d.Marks) w.WriteLine(JsonSerializer.Serialize(new object?[] { "m", m.T, m.Kind, m.Note }));
                foreach (var p in d.Phases) w.WriteLine(JsonSerializer.Serialize(new object?[] { "p", p.Name, p.T0, p.T1, JsonSerializer.SerializeToElement(p.Meta, Json.Options) }));
                foreach (var t in d.Traces) w.WriteLine(JsonSerializer.Serialize(new object?[] { "tr", t.T, t.Target, JsonSerializer.SerializeToElement(t.Data, Json.Options) }));
            }
        }
        catch { try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } throw; }
        int id;
        try { id = Create(h); }
        catch { try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } throw; }   // full disk, access denied: the finished temporary file must not stay behind, invisible
        try { File.Move(tmp, LinesPath(id), true); }   // the empty file Create reserved is ours: replaced by the finished one
        catch { try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Delete(id); throw; }   // a write failure must not leave an empty session listed with the full header
        return id;
    }
}

/// <summary>Single background writer: measurement threads only enqueue, the disk is touched every ~0.4 s.</summary>
public sealed class SessionWriter
{
    public const int DefaultCapacity = 200_000;
    readonly Channel<string> ch;
    readonly Task pump;
    long dropped;

    /// <summary>Lines refused because the disk did not keep up and the queue was full (the newest are the ones dropped).</summary>
    public int Dropped => (int)Interlocked.Read(ref dropped);

    public SessionWriter(string path, int capacity = DefaultCapacity)
    {
        // bounded: a disk that stalls cannot make the queue eat all the memory; what does not fit is dropped and counted, never blocking a measuring thread
        ch = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        pump = Task.Run(async () =>
        {
            try
            {
                await using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                await using var w = new StreamWriter(fs, new UTF8Encoding(false));
                var reader = ch.Reader;
                while (await reader.WaitToReadAsync())
                {
                    await Task.Delay(400);
                    while (reader.TryRead(out var line)) await w.WriteLineAsync(line);
                    await w.FlushAsync();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // disk full, file locked, folder gone: say so, and stop accepting lines so the queue cannot grow without limit
                Failure = e;
                ch.Writer.TryComplete(e);
            }
        });
    }

    /// <summary>Set when writing to disk failed; the measurements taken after that are no longer being saved.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>False once the writer stopped (finished or failed).</summary>
    public bool IsAccepting => Failure is null && !ch.Reader.Completion.IsCompleted;

    // A failed writer is reported by Failure, not counted here. Failure is tested rather than Reader.Completion alone: after a failure with lines still queued
    // nobody reads them, Completion never ends, and every later line would be counted as "disk too slow".
    void Put(string line) { if (!ch.Writer.TryWrite(line) && Failure is null && !ch.Reader.Completion.IsCompleted) Interlocked.Increment(ref dropped); }

    public void Sample(double t, string series, double? v, bool ok, string info) => Put(JsonSerializer.Serialize(new object?[] { "s", Math.Round(t, 3), series, v.HasValue && double.IsFinite(v.Value) ? Math.Round(v.Value, 3) : null, ok ? 1 : 0, info }));  // NaN/Infinity are not JSON numbers
    public void Mark(double t, string kind, string note) => Put(JsonSerializer.Serialize(new object?[] { "m", t, kind, note }));
    public void Phase(string name, double t0, double t1, PhaseMeta meta) => Put(JsonSerializer.Serialize(new object?[] { "p", name, t0, t1, JsonSerializer.SerializeToElement(meta, Json.Options) }));
    public void Trace(double t, string target, TraceResult r) => Put(JsonSerializer.Serialize(new object?[] { "tr", t, target, JsonSerializer.SerializeToElement(r, Json.Options) }));

    public async Task CompleteAsync()
    {
        ch.Writer.TryComplete();
        await pump;
    }
}
