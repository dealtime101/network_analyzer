# NetworkAnalyzer — local network analyzer for Windows

Lag diagnosis tool: simultaneous measurements (gateway, 3 independent Internet destinations, a custom destination, DNS, Wi-Fi, the PC's traffic), saturation / bufferbloat test, analysis of the router's QoS configuration (manual entry), exportable HTML report. The web interface is served **on `127.0.0.1` only**, needs no administrator rights, and is available in **English (default) and French** (switch in the header; the choice is remembered). The code, the data formats and the API are in English.

.NET 10 application (Kestrel + one embedded web page, no NuGet dependency at run time). Version history: see `<Version>` in `src/NetworkAnalyzer/NetworkAnalyzer.csproj`.

Français : voir [README.fr.md](README.fr.md).

## Run

Requirement: the **.NET 10** runtime (ASP.NET Core).

```text
NetworkAnalyzer.exe            # opens http://127.0.0.1:8765 in the browser
NetworkAnalyzer.exe --no-browser --port 8765
```

Windowed build (no browser, same engine, any free port): `NetworkAnalyzerWindow.exe`, built with `dotnet publish src/NetworkAnalyzer.Window -c Release -r win-x64 --self-contained -p:PublishSingleFile=true`. It needs the WebView2 runtime (included in Windows 11).

From the sources: `dotnet run --project src/NetworkAnalyzer`. Closing the window (or Ctrl+C) stops the running monitoring cleanly.

Data: `%LOCALAPPDATA%\NetworkAnalyzer` (one session = `sessions\<n>.meta.json` + `<n>.jsonl`, plus `config.json`). Set `NA_DATA` to change the folder. Nothing is sent anywhere else.

## Protocol to capture a lag episode

1. **Monitoring** tab: start 30 minutes, with the game server as the custom destination (`host` or `host:port`).
2. For a lag you cannot predict, switch on **continuous monitoring** (Router tab, desktop window only): one-hour sessions are recorded back to back, with an icon in the notification area (open, pause, quit; closing the window only hides it). The oldest segments are deleted past a maximum age (default 48 h) and total size (default 500 MB); a segment holding a marked lag is kept. Starting a session yourself closes the running segment.
3. (Even without your signal, a traceroute starts by itself when a target stays degraded for about 5 s: at most once every 2 minutes and 6 times a session, never during a saturation test; it is marked `auto_lag` in the session, distinct from your own marks.) At the first sign of lag, click **"I'm lagging now"** (a traceroute starts in the background). In the desktop window (`NetworkAnalyzerWindow.exe`) you can instead press the global shortcut **Ctrl+Alt+L** from inside the game, with no Alt+Tab: a short sound confirms it. The shortcut can be changed or cleared in the Router tab (applied when the window next starts); if another program already uses it, the window says so.
4. Afterwards: **Diagnosis** tab (hypotheses, evidence, limits, next test), then the **HTML report** / CSV / JSON. To complain to your provider, tick the sessions in **History** and click **Evidence file for the provider**: a short document with the dated incidents (and their time zone), router versus Internet figures, the route traces taken during incidents and the method with its limits, worded as hypotheses. To ask for help on a forum, tick **Anonymised copy** in the Diagnosis tab (report, CSV, JSON, and `anon=1` on the evidence file): addresses, network and device names and free texts become stable pseudonyms such as "Host A", screenshots are left out, and the preview links show exactly what would be shared. The masking is best effort: read it before you share it.
5. Outside lag periods: **History › Guided experiment** walks you through a comparison (Wi-Fi then Ethernet, or router QoS off then on): you name two variants and a number of repetitions, and the tool proposes each step in turn (A, B, A, B...), checks that the active connection is the one the step needs, announces the data the saturation test will use, files every test under its variant and repetition, and shows the median gap with the spread between repetitions. (The manual way still works: several **Saturation tests** with different labels, then **History › Compare**.)

## What is measured, and how

| Measurement | Method | Rights |
| --- | --- | --- |
| Latency | `System.Net.NetworkInformation.Ping` (Windows ICMP API, ≈ 1 ms; "<1 ms" = 0.5 ms), 1 request/s/target; TCP fallback if ICMP is silent | no |
| DNS | direct UDP/53 query to the configured resolver (Windows' cache bypassed) + "cold" test + 1.1.1.1 reference | no |
| Interfaces, gateway, DNS, VPN | `NetworkInterface`; the interface really used = `GetBestInterface` towards 1.1.1.1 | no |
| Wi-Fi | `netsh wlan show interfaces` (signal %, channel, band, **link** rates, French and English labels) + neighbours on the same channel | no (Windows may require the location permission) |
| PC traffic | counters of ONE interface — **no per-process attribution** (not reliable without admin/capture) | no |
| Path | pings with increasing TTL on demand; a loss on an intermediate hop with no loss at the destination is not a real loss | no |
| Saturation | 4 HTTPS streams to speed.cloudflare.com, idle/↓/recovery/↑/recovery, duration **and** volume caps, confirmation, cancellable | no |

Definitions: median; p95 = nearest rank; loss = unanswered ÷ sent (a system sleep is not a loss); **jitter = mean of |RTT(i) − RTT(i−1)|** between consecutive replies (a loss breaks the chain).

Conclusions are always **hypotheses** (evidence, counter-evidence, limits, confidence level, next test), never confirmed causes.

## TP-Link router / QoS

The application **does not connect to the router** (no common documented TP-Link API; it would need a password, which is never requested nor stored) and **changes no setting**. *Router & QoS* tab: exact model, hardware version, firmware, QoS state/type, limits and unit, priorities (durations), bandwidth rules, screenshots. It compares them with the measured throughput, tells **prioritisation from SQM**, never assumes SQM exists, proposes changes with justification and rollback, and provides a before/after protocol.

## Languages and code conventions

- Everything in the code base is English: identifiers, comments, JSON keys, stored values (`wifi`, `upstream`, `router_qos`, `high`…), commit messages.
- Text shown to people is localized (`en` default, `fr`): the server builds every sentence through `Loc.T(key, …)` (`src/NetworkAnalyzer/Loc.cs`, tables next to the code that uses them) and the page through its own dictionary. The language comes from `?lang=` or the `X-Lang` header.
- Session files hold codes, numbers and user input only — never a translated sentence — so a session recorded in one language reads in the other.
- Adding a language = adding a column to those tables; a test checks that every key exists in every language with the same placeholders.

## Development

```text
dotnet test        # 135 tests: statistics, parsers, DNS, 11 simulated incident scenarios, localization, load test (fake server), report, API
```

Each delivery bumps `<Version>` in `src/NetworkAnalyzer/NetworkAnalyzer.csproj` (shown in the interface and the report).

## Known limits

**Profiles.** In **Live**, once a setup is filled in (duration, label, connection, custom destination such as a game server `host:port`), type a name and **Save as profile** (30 characters, 20 profiles at most). Picking a profile fills the form; starting a session from it keeps a copy of the values used in the session header, so changing or deleting the profile later never rewrites the history. History shows the profile next to the label and filters by it.

**Local-network saturation test between two PCs.** On the second PC, **Saturation test › Test server for another PC** starts a temporary server (off by default; explicit confirmation, 5–60 minutes, a volume ceiling, its own port 8766 apart from the interface, a random 6-digit pairing code required on every request; it stops alone when the time or the volume is used up). On this PC, open **Test towards another PC**, type the address and the code it shows, and run the test as usual: if the latency under load rises here too, the cause is your Wi-Fi or cabling, not the Internet line. Windows may ask to let the application through its firewall: allow private networks only. The link is plain HTTP, the code is access control, not encryption.

Traffic = this PC only. Radio interference is not measured. The saturation test is indicative (server, Wi-Fi, PC may cap the throughput). Routers sometimes handle ICMP at low priority.
