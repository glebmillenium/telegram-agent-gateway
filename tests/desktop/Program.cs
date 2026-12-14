using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows.Forms;
using TelegramGateway;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is not [var build]) return 2;
        build = Path.GetFullPath(build);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(build, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        // Isolated fixture only; the resolver uses the published application's SQLite native library.
        var sqlite = Path.Combine(build, "e_sqlite3.dll");
        if (File.Exists(sqlite)) System.Runtime.InteropServices.NativeLibrary.Load(sqlite);
        return Run();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int Run()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var config = new GatewayConfig
        {
            Port = port,
            StateDirectory = Path.Combine(Path.GetTempPath(), "gateway-menu-" + Guid.NewGuid().ToString("N"))
        };
        var assembly = typeof(GatewayConfig).Assembly;
        object New(string name, params object[] arguments) =>
            Activator.CreateInstance(assembly.GetType("GatewayTray." + name, throwOnError: true)!, arguments)!;
        var host = (IAsyncDisposable)New("GatewayHost", config);
        using var status = (IDisposable)New("GatewayStatus", config, host);
        using var tray = (ApplicationContext)New("GatewayStatusTray", status);
        var type = tray.GetType();
        var menu = (ContextMenuStrip)type.GetField("menu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
        var icon = (NotifyIcon)type.GetField("icon", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
        ToolStripItem Item(string title) => menu.Items.Cast<ToolStripItem>().Single(item => item.Text == title);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        async Task<bool> IsHealthy()
        {
            try { using var response = await http.GetAsync(config.ApiBase + "/health").ConfigureAwait(false); return response.IsSuccessStatusCode; }
            catch (HttpRequestException) { return false; }
            catch (TaskCanceledException) { return false; }
        }
        async Task WaitFor(Func<Task<bool>> condition, string name)
        {
            var end = DateTime.UtcNow.AddSeconds(12);
            do
            {
                if (await condition()) { Console.WriteLine("PASS " + name); return; }
                await Task.Delay(100);
            } while (DateTime.UtcNow < end);
            throw new InvalidOperationException(name);
        }

        type.GetMethod("Open", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tray, [false]);
        var failure = 0;
        using var timer = new System.Windows.Forms.Timer { Interval = 300 };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                var stop = Item("Остановить");
                var start = Item("Запустить");
                await WaitFor(async () => stop.Enabled && await IsHealthy(), "tray starts actual host");
                var overview = (System.Windows.Window)type.GetField("overview", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
                var tabs = (System.Windows.Controls.TabControl)overview.FindName("Tabs")!;
                tabs.SelectedItem = overview.FindName("JournalTab");
                var journal = (System.Windows.Controls.TextBlock)overview.FindName("JournalState")!;
                await WaitFor(() => Task.FromResult(journal.Text.Contains("записей нет")), "WPF journal reads the isolated SQLite state");
                overview.Close();
                await WaitFor(async () => !overview.IsVisible && await IsHealthy(), "closing WPF overview leaves the gateway running");
                stop.PerformClick();
                await WaitFor(async () => start.Enabled && icon.Visible && !await IsHealthy(), "Stop releases the port and leaves tray visible");
                start.PerformClick();
                await WaitFor(async () => stop.Enabled && await IsHealthy(), "Start reopens the port in the same process");
                Item("Выход").PerformClick();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                failure = 1;
                tray.ExitThread();
            }
        };
        try
        {
            timer.Start();
            Application.Run(tray);
            if (IsHealthy().GetAwaiter().GetResult()) throw new InvalidOperationException("Exit left the port open");
            if (failure == 0) Console.WriteLine("PASS Exit stops the host and ends the UI loop");
            return failure;
        }
        finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}