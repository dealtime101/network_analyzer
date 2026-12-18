using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetworkAnalyzer;

/// <summary>The start-up logic of Program.cs, kept here so that it can be tested.</summary>
public static class Launcher
{
    public const string Usage = "NetworkAnalyzer [--port 8765] [--no-browser]\nLocal network analyzer: interface on http://127.0.0.1:<port> (reachable from this computer only).";

    /// <summary>Is this the answer of a Network Analyzer's /api/identity? Whatever else is listening on the port
    /// (any JSON, not JSON at all) just gives false: it must never stop the start-up.</summary>
    public static bool IsNetworkAnalyzer(string answer)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(answer);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("app", out var a)
                && a.ValueKind == System.Text.Json.JsonValueKind.String
                && a.GetString() == "NetworkAnalyzer";
        }
        // an invalid \u escape (a lone surrogate) fails in GetString() with InvalidOperationException, not JsonException
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>Waits for the host's own shutdown (Ctrl+C, SIGTERM, which Windows also raises when the console window is closed), then closes the running
    /// session and releases the host. The host's console lifetime does not listen to SIGHUP (terminal closed on Linux and macOS), so it is registered here
    /// and turned into the same orderly stop. WaitForShutdownAsync already stops the host itself, so there is no second stop here; the
    /// session is closed whatever happens, and a failure while doing so is reported, not thrown.</summary>
    public static async Task WaitAndShutDownAsync(Microsoft.AspNetCore.Builder.WebApplication web, Func<Task> stopSession)
    {
        PosixSignalRegistration? hup = null;
        try { hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; web.Lifetime.StopApplication(); }); }
        catch (Exception e) when (e is PlatformNotSupportedException or ArgumentException) { }   // no SIGHUP on this platform: the host's own signals remain
        try { await web.WaitForShutdownAsync(); }
        finally
        {
            hup?.Dispose();
            try { await stopSession(); }
            catch (Exception e) { Console.Error.WriteLine($"[shutdown] closing the running session failed: {e.Message}"); }
            finally { await web.DisposeAsync(); }
        }
    }

    public sealed record Options(int Port, bool OpenBrowser, bool Help, string? Error);

    /// <summary>Command line → options. Anything wrong is reported in Error (never silently ignored).</summary>
    public static Options ParseArgs(string[] args)
    {
        int port = 8765;
        bool open = true;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port":
                    if (i + 1 >= args.Length) return new Options(port, open, false, "--port needs a value (1-65535).");
                    var text = args[++i];
                    if (!int.TryParse(text, out var p) || p is < 1 or > 65535) return new Options(port, open, false, $"--port must be a number between 1 and 65535 (got '{text}').");
                    port = p;
                    break;
                case "--no-browser": open = false; break;
                case "--help" or "-h" or "/?": return new Options(port, open, true, null);
                default: return new Options(port, open, false, $"Unknown option '{args[i]}'.");
            }
        }
        return new Options(port, open, false, null);
    }

    /// <summary>How to open `url` in the default browser on this platform, or null when nothing is known for it
    /// (the caller then tells the user to open the address by hand). The flags are parameters only for tests.</summary>
    public static ProcessStartInfo? BrowserCommand(string url, bool? windows = null, bool? macOS = null, bool? linux = null)
    {
        if (windows ?? OperatingSystem.IsWindows()) return new ProcessStartInfo(url) { UseShellExecute = true };
        if (macOS ?? OperatingSystem.IsMacOS()) return Detached("open", url);
        if (linux ?? OperatingSystem.IsLinux()) return Detached("xdg-open", url);
        return null;
    }

    /// <summary>Opener run through sh with its output sent to /dev/null: a browser started by it keeps the inherited descriptors for its whole life, and a pipe
    /// that nobody reads would fill up and block it (or fail its writes once this program is gone). The URL is a separate argument ($1), never part of the script.</summary>
    static ProcessStartInfo Detached(string opener, string url)
    {
        var psi = new ProcessStartInfo("sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"{opener} \"$1\" >/dev/null 2>&1");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add(url);
        return psi;
    }
}
