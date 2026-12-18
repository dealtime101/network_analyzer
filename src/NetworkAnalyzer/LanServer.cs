using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NetworkAnalyzer;

/// <summary>
/// Temporary test server for a saturation test between two PCs of the same home network (NET600.8).
/// The other PC runs this server; this PC points its saturation test at it, so the line to the Internet is out of the picture.
/// It is never on by itself: the user starts it, with a volume ceiling and a duration; it stops alone when either is used up.
/// It listens on its own port, apart from the interface (which stays on 127.0.0.1), and answers only the two paths of the load test
/// (/__down?bytes=N, /__up) and /__ping, and only to a request that carries the 6-digit pairing code in X-Pair-Code.
/// Plain HTTP on the local network: the code keeps a stranger on the same network from using it, it is not encryption.
/// </summary>
public sealed class LanServer
{
    public const int DefaultPort = 8766, DefaultMinutes = 10, MaxMinutes = 60, DefaultCapMb = 1000, MaxCapMb = 5000, MaxRequestMb = 100;
    const int Chunk = 65536;

    readonly object gate = new();
    WebApplication? web;
    bool starting;
    CancellationTokenSource? timer;
    string code = "";
    int port;
    long capBytes, bytes;
    double endsAt;

    public bool Running { get { lock (gate) return web != null; } }

    /// <summary>The port to answer on (0 = any free one, for tests) is read back after the start.</summary>
    public async Task<object> StartAsync(int wantPort, int minutes, int capMb)
    {
        lock (gate)
        {
            if (web != null || starting) throw new ApiException(Loc.T("err.lan_running"), 409);
            starting = true;
        }
        WebApplication? w = null;
        try
        {
            var newCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Any, wantPort));
            w = builder.Build();
            lock (gate) { code = newCode; bytes = 0; capBytes = (long)capMb * 1_000_000; }
            w.Run(ctx => Handle(ctx));
            try { await w.StartAsync(); }
            catch (Exception e) when (e is IOException or SocketException) { throw new ApiException(Loc.T("err.lan_port", wantPort), 409); }
            var bound = new Uri(w.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
            var cts = new CancellationTokenSource();
            lock (gate) { web = w; port = bound; endsAt = Clock.Now() + minutes * 60; timer = cts; }
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromMinutes(minutes), cts.Token); await StopAsync(); }
                catch (OperationCanceledException) { }
            });
            return Status();
        }
        catch { if (w != null) await w.DisposeAsync(); throw; }
        finally { lock (gate) starting = false; }
    }

    public async Task StopAsync()
    {
        WebApplication? w;
        CancellationTokenSource? t;
        lock (gate) { w = web; t = timer; web = null; timer = null; }
        t?.Cancel();
        if (w == null) return;
        try { await w.StopAsync(TimeSpan.FromSeconds(2)); } finally { await w.DisposeAsync(); }
    }

    public object Status()
    {
        lock (gate)
            return new
            {
                running = web != null, port, code = web != null ? code : null,
                addresses = web != null ? Addresses().Select(a => $"http://{a}:{port}").ToList() : new List<string>(),
                used_mb = Math.Round(Interlocked.Read(ref bytes) / 1e6, 1), cap_mb = capBytes / 1_000_000,
                remaining_s = web != null ? (int)Math.Max(0, endsAt - Clock.Now()) : 0,
            };
    }

    /// <summary>Addresses of this PC on its connected networks (IPv4, not loopback): what to type on the other PC.</summary>
    static List<string> Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => a.Address.ToString()).Distinct().ToList();

    /// <summary>Takes n bytes from the ceiling; false when it is used up. One shared budget, like the client's.</summary>
    bool Take(int n)
    {
        long now = Interlocked.Add(ref bytes, n);
        return now <= Volatile.Read(ref capBytes);
    }

    async Task Handle(HttpContext ctx)
    {
        string mine;
        lock (gate) mine = code;
        var given = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Pair-Code"].ToString());
        if (mine.Length == 0 || !CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(mine))) { ctx.Response.StatusCode = 403; return; }
        var path = ctx.Request.Path.Value;
        if (path == "/__ping") { ctx.Response.StatusCode = 200; await ctx.Response.WriteAsync("ok"); return; }
        if (Interlocked.Read(ref bytes) >= Volatile.Read(ref capBytes)) { ctx.Response.StatusCode = 429; return; }   // ceiling used up
        var ct = ctx.RequestAborted;
        if (path == "/__down" && ctx.Request.Method == "GET")
        {
            long want = long.TryParse(ctx.Request.Query["bytes"], out var b) ? Math.Clamp(b, 0, MaxRequestMb * 1_000_000L) : 0;
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength = want;
            var block = new byte[Chunk];
            for (long sent = 0; sent < want;)
            {
                int len = (int)Math.Min(Chunk, want - sent);
                if (!Take(len)) { ctx.Abort(); return; }   // never end a half body as if it were whole
                await ctx.Response.Body.WriteAsync(block.AsMemory(0, len), ct);
                sent += len;
            }
            return;
        }
        if (path == "/__up" && ctx.Request.Method == "POST")
        {
            var buf = new byte[Chunk];
            int n;
            while ((n = await ctx.Request.Body.ReadAsync(buf, ct)) > 0)
                if (!Take(n)) { ctx.Response.StatusCode = 429; return; }
            ctx.Response.StatusCode = 200;
            return;
        }
        ctx.Response.StatusCode = 404;
    }
}
