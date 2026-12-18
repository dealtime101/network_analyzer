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
        var form = new Form { Text = $"Network Analyzer {AppVersion.Display}", Width = Math.Min(1280, Screen.PrimaryScreen!.WorkingArea.Width), Height = Math.Min(860, Screen.PrimaryScreen!.WorkingArea.Height), StartPosition = FormStartPosition.CenterScreen };
        form.Controls.Add(view);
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
        // Closing the window ends the running measurement cleanly, like Ctrl+C on the console build.
        try { app.StopSessionAsync().GetAwaiter().GetResult(); }
        catch (Exception e) { MessageBox.Show($"Closing the running session failed: {e.Message}", "Network Analyzer"); }
        web.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return 0;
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
