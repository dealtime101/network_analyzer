# Changelog

## 1.2.0

Result of audit 600: nine new features and a long list of fixes. Everything stays local: nothing is sent anywhere.

### New

- **Lag shortcut.** A global keyboard shortcut (default `Ctrl+Alt+L`, changeable in the Router tab) marks a lag from the desktop window without leaving the game. A short sound confirms it.
- **Automatic traceroute.** When a target stays degraded (at least half of the last 6 probes lost, or latency far above the session's own baseline), a traceroute starts by itself and is marked `auto_lag`. At most one per 2 minutes and 6 per session, never during a load phase.
- **Trends.** History shows a day-of-week by hour grid built from the kept sessions, filterable by connection.
- **Continuous monitoring.** Optional (desktop window): one-hour segments recorded back to back, oldest ones deleted past an age and a size limit (48 h and 500 MB by default); a segment holding a marked lag is kept. Tray icon with Open, Pause/Resume and Quit; closing the window hides it.
- **Evidence file.** One short page for your internet provider's support, from one or several sessions: dated incidents, router versus Internet comparison, traceroutes around each incident, how it was measured.
- **Anonymised export.** The report, CSV, JSON and evidence file can be exported anonymised (addresses, network and device names, router details, labels and notes replaced by stable pseudonyms; screenshots left out), with a preview before sharing. Best effort: read the preview.
- **Guided experiments.** Wi-Fi versus Ethernet, or router QoS off versus on: you name two variants and 2 to 5 repetitions, the tool proposes each step in turn (A, B, A, B), checks the active connection, announces the data volume, files every test under its variant, then shows the median gap and the spread between repetitions.
- **Saturation test between two PCs.** A temporary test server on a second PC (off by default; explicit confirmation, duration, volume ceiling, own port, 6-digit pairing code) isolates your local network from your Internet line. Windows may ask to allow the application through its firewall (private networks only). Plain HTTP: the code is access control, not encryption.
- **Profiles.** Save a setup by game or usage (destination `host:port`, duration, label, connection). Picking it fills the form; a session keeps a copy of the values used, so editing a profile never rewrites history. History filters by profile.

### Fixed and hardened

- **Data and diagnosis:** unmeasured traffic is no longer read as low traffic; diagnosis uses only valid capacity; cold DNS failures, upstream outages, sustained-traffic and Wi-Fi signal dips handled; router limit compared with the plan; jitter on short series.
- **Reliability:** failed or crashed measuring loops are flagged and restarted; unreadable session headers are rebuilt from the journal; no configuration save over an invalid file without a copy; load test ends in error when the server is unreachable and keeps the last sample at the volume cap.
- **Concurrency:** one automatic start per simultaneous marks, late samples no longer lost in the live view, second stop waits for the first.
- **Security:** `netsh` run from System32, framing forbidden (`frame-ancestors`, `X-Frame-Options`), host header checked, roslyn and semgrep findings fixed.
- **Accessibility and comfort:** dark mode contrast, named buttons, live regions, decimal comma in French, window sized to the work area.
- **Compatibility:** Linux Wi-Fi names, internationalised host names, WebView2 data under `LocalAppData`, WebView2 package pinned.

### Known limits

- The shortcut, tray icon and hide-on-close need a real Windows desktop; the new pages were checked by tests, not by hand in a browser.
- The anonymiser is best effort: values shorter than 3 characters are not replaced, and the CSV has no warning banner.
- The two-PC test and the experiments were tested against a local server, not between two real machines.
