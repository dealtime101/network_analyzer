using Microsoft.Web.WebView2.WinForms;
using NetworkAnalyzer;

namespace NetworkAnalyzer.Window;

static class Program
{
    [STAThread]
    static int Main()
    {
        ApplicationConfiguration.Initialize();
        // The engine is the one of NetworkAnalyzer.exe; port 0 = any free port, so several windows never clash.
        var app = new App();
        Microsoft.AspNetCore.Builder.WebApplication web;
        int port;
        try { (web, port) = Api.StartAsync(app, 0).GetAwaiter().GetResult(); }
        catch (Exception e)  // no window exists yet: say why instead of closing silently
        {
            MessageBox.Show($"The local server could not start:\n{e.Message}", "Network Analyzer");
            return 1;
        }
        var view = new WebView2 { Dock = DockStyle.Fill };
        var form = new HotkeyForm { Text = $"Network Analyzer {AppVersion.Display}", Width = Math.Min(1280, Screen.PrimaryScreen!.WorkingArea.Width), Height = Math.Min(860, Screen.PrimaryScreen!.WorkingArea.Height), StartPosition = FormStartPosition.CenterScreen };
        form.Controls.Add(view);
        // Continuous monitoring (settings): segments recorded back to back while the window lives in the notification area.
        using var stop = new CancellationTokenSource();
        _ = app.Continuous.RunAsync(stop.Token);
        bool quitting = false;
        using var tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "Network Analyzer" };
        var menu = new ContextMenuStrip();
        void ShowForm() { form.Show(); form.WindowState = FormWindowState.Normal; form.Activate(); }
        menu.Items.Add("Open", null, (_, _) => ShowForm());
        var pauseItem = new ToolStripMenuItem("Pause continuous monitoring");
        pauseItem.Click += async (_, _) =>
        {
            try { await app.Continuous.SetPausedAsync(!app.Continuous.Paused); }
            catch (Exception e) { MessageBox.Show($"Could not change the monitoring: {e.Message}", "Network Analyzer"); }
        };
        menu.Items.Add(pauseItem);
        menu.Items.Add("Quit", null, (_, _) => { quitting = true; form.Close(); });
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowForm();
        // the icon shows the state; closing the window only hides it while the continuous monitoring is on, "Quit" in the icon's menu really ends it
        using var refresh = new System.Windows.Forms.Timer { Interval = 3000 };
        refresh.Tick += (_, _) =>
        {
            bool on = app.Config.Load().ContinuousEnabled;
            tray.Visible = on;
            pauseItem.Text = app.Continuous.Paused ? "Resume continuous monitoring" : "Pause continuous monitoring";
            tray.Text = !on ? "Network Analyzer" : app.Continuous.Paused ? "Network Analyzer - monitoring paused" : app.Continuous.Recording ? "Network Analyzer - monitoring" : "Network Analyzer - waiting";
        };
        refresh.Start();
        form.FormClosing += (_, e) =>
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing && app.Config.Load().ContinuousEnabled) { e.Cancel = true; form.Hide(); }
        };
        // The shortcut marks a lag whatever application has the focus (a game in full screen): no Alt+Tab, the traceroute starts during the problem.
        form.OnHotkey = () =>
        {
            System.Media.SystemSounds.Asterisk.Play();   // brief confirmation: the user is looking at a game, not at this window
            _ = Task.Run(() =>
            {
                try { app.Mark("hotkey"); }
                catch (Exception e) { Console.Error.WriteLine($"[hotkey] the lag mark failed: {e.Message}"); System.Media.SystemSounds.Hand.Play(); }
            });
        };
        form.HandleCreated += (_, _) =>
        {
            var wanted = app.Config.Load().MarkHotkey;
            if (string.IsNullOrWhiteSpace(wanted)) return;   // switched off in the settings
            if (!form.RegisterHotkey(wanted))
                MessageBox.Show($"The shortcut {wanted} could not be registered: it is invalid or another program already uses it.\n\nChoose another one in the settings (Router tab), or clear the field to switch the shortcut off.", "Network Analyzer");
        };
        form.Load += async (_, _) =>
        {
            try
            {
                // Data folder under LocalAppData: the default one sits next to the exe, which fails in Program Files or on a read-only share.
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkAnalyzer", "WebView2");
                await view.EnsureCoreWebView2Async(await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, data));
                // The page lives on the loopback server: anything else (a link in the report, say) goes to the real browser.
                view.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
                view.CoreWebView2.NavigationStarting += (_, e) =>
                {
                    // Parsed components, not a string prefix: a loopback URL whose "port" is really userinfo for another host, or a longer port number, must not pass.
                    if (!(Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Scheme == "http" && u.Host == "127.0.0.1" && u.Port == port && string.IsNullOrEmpty(u.UserInfo)))
                    { e.Cancel = true; OpenExternal(e.Uri); }
                };
                view.CoreWebView2.Navigate($"http://127.0.0.1:{port}");
            }
            catch (Exception ex)  // no WebView2 runtime (Windows 10 without Edge): say so, point to the browser build
            {
                MessageBox.Show($"The WebView2 runtime is missing or failed to start:\n{ex.Message}\n\nInstall it from https://go.microsoft.com/fwlink/p/?LinkId=2124703, or use NetworkAnalyzer.exe (browser).", "Network Analyzer");
                form.Close();
            }
        };
        Application.Run(form);
        stop.Cancel();
        tray.Visible = false;
        // Closing the window ends the running measurement cleanly, like Ctrl+C on the console build.
        try { app.StopSessionAsync().GetAwaiter().GetResult(); }
        catch (Exception e) { MessageBox.Show($"Closing the running session failed: {e.Message}", "Network Analyzer"); }
        web.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>The main window, which also owns the global shortcut: RegisterHotKey delivers WM_HOTKEY to the window that registered it.</summary>
    sealed class HotkeyForm : Form
    {
        const int WmHotkey = 0x0312, Id = 0x4E41, NoRepeat = 0x4000;   // MOD_NOREPEAT: holding the keys down marks once
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        bool registered;
        public Action? OnHotkey;   // a field: a public property on a Form would have to say how the designer serialises it (WFO1000)

        /// <summary>False when the text is not a valid shortcut or another program already holds it.</summary>
        public bool RegisterHotkey(string text)
        {
            if (!Hotkey.TryParse(text, out var modifiers, out var vk)) return false;
            return registered = RegisterHotKey(Handle, Id, modifiers | NoRepeat, vk);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmHotkey && m.WParam.ToInt32() == Id) OnHotkey?.Invoke();
            else base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (registered) { UnregisterHotKey(Handle, Id); registered = false; }
            base.OnHandleDestroyed(e);
        }
    }

    static void OpenExternal(string url)
    {
        // Only web links: never hand an arbitrary scheme (file:, ms-*:) to the shell.
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)   // no browser associated, or a policy blocks it: an event handler must not crash a measurement
            {
                MessageBox.Show($"No browser could be opened for this link:\n{ex.Message}\n\nOpen it yourself:\n{u.AbsoluteUri}", "Network Analyzer");
            }
        }
    }
}
