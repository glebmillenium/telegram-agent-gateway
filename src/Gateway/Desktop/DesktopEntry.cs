using System.Windows.Forms;

namespace GatewayTray;

internal static class DesktopEntry
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    internal static Task<int> RunDefaultAsync(bool minimized = false) =>
        RunAsync(Path.Combine(AppContext.BaseDirectory, "gateway.json"), minimized, direct: true);

    internal static Task<int> RunAsync(string file, bool minimized, bool direct = false)
    {
        var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            if (direct) FreeConsole();
            try
            {
                DesktopSecrets.Load(file);
                var config = TelegramGateway.GatewayConfig.Load(file);
                using var mutex = new Mutex(true, $"Local\\TelegramAgentGateway.Desktop.{config.Port}", out var first);
                using var show = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\TelegramAgentGateway.Show.{config.Port}");
                if (!first)
                {
                    if (!minimized) show.Set();
                    result.SetResult(0);
                    return;
                }
                try
                {
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    var host = new GatewayHost(config);
                    try
                    {
                        using var gateway = new GatewayStatus(config, host);
                        using var tray = new GatewayStatusTray(gateway);
                        using var activation = new System.Windows.Forms.Timer { Interval = 200 };
                        activation.Tick += (_, _) => { if (show.WaitOne(0)) tray.ShowOverview(); };
                        activation.Start();
                        tray.Open(minimized);
                        Application.Run(tray);
                    }
                    finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                }
                finally { mutex.ReleaseMutex(); }
                result.SetResult(0);
            }
            catch (Exception ex)
            {
                if (direct && !minimized)
                    MessageBox.Show(File.Exists(file)
                        ? "Не удалось запустить шлюз. Проверьте gateway.json."
                        : "Положите gateway.json рядом с Gateway.exe.",
                        "Telegram-шлюз", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else
                    Console.Error.WriteLine($"Gateway desktop failed ({ex.GetType().Name}).");
                result.SetResult(1);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}

internal sealed class GatewayStatusTray : ApplicationContext
{
    readonly GatewayStatus gateway;
    readonly NotifyIcon icon = new();
    readonly ContextMenuStrip menu = new();
    readonly ToolStripMenuItem status = new("Проверяю состояние шлюза…") { Enabled = false };
    readonly ToolStripMenuItem start = new("Запустить") { Enabled = false };
    readonly ToolStripMenuItem stop = new("Остановить") { Enabled = false };
    readonly ToolStripMenuItem restart = new("Перезапустить") { Enabled = false };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    readonly Icon ready = TrayArtwork.Create(TrayArtwork.Healthy);
    readonly Icon absent = TrayArtwork.Create(TrayArtwork.Offline);
    readonly Icon attention = TrayArtwork.Create(TrayArtwork.Attention);
    readonly CancellationTokenSource lifetime = new();
    BotOverview? overview;
    bool checking;
    bool changing;
    bool closing;
    bool exiting;

    public GatewayStatusTray(GatewayStatus gateway)
    {
        this.gateway = gateway;
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.AddRange([start, stop, restart]);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Обзор ботов", null, (_, _) => ShowOverview());
        menu.Items.Add("Обновить статус", null, async (_, _) => await Refresh());
        menu.Items.Add("Выход", null, async (_, _) => await Quit());
        icon.ContextMenuStrip = menu;
        icon.Icon = attention;
        icon.Text = "Telegram-шлюз: проверка";
        icon.Visible = true;
        icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowOverview(); };
        start.Click += async (_, _) => await Change(GatewayCommand.Start);
        stop.Click += async (_, _) => await Change(GatewayCommand.Stop);
        restart.Click += async (_, _) => await Change(GatewayCommand.Restart);
        menu.Opening += async (_, _) => await Refresh();
        timer.Tick += async (_, _) => await Refresh();
        timer.Start();
    }

    internal void Open(bool minimized)
    {
        if (!minimized) ShowOverview();
        Application.Idle += StartOnce;
    }

    async void StartOnce(object? sender, EventArgs e)
    {
        Application.Idle -= StartOnce;
        await Change(GatewayCommand.Start);
    }

    async Task Quit()
    {
        if (exiting) return;
        exiting = true;
        timer.Stop();
        menu.Enabled = false;
        while (changing) await Task.Delay(50);
        try { await gateway.Change(GatewayCommand.Stop, CancellationToken.None); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Gateway shutdown failed ({ex.GetType().Name}).");
        }
        ExitThread();
    }

    internal void ShowOverview()
    {
        if (exiting) return;
        if (overview is { IsDisposed: false })
        {
            if (overview.WindowState == FormWindowState.Minimized)
                overview.WindowState = FormWindowState.Normal;
            overview.Show();
            overview.Activate();
            return;
        }

        overview = new BotOverview(gateway, Change);
        overview.FormClosing += (_, e) =>
        {
            if (exiting || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            overview.Hide();
        };
        overview.Show();
        overview.Activate();
        _ = Refresh();
    }

    void Apply(GatewaySnapshot state)
    {
        overview?.UpdateControls(changing ? null : state);
        start.Enabled = !changing && state.CanStart;
        stop.Enabled = restart.Enabled = !changing && state.CanStop;
        status.Text = $"Шлюз: {state.Label}";
        icon.Text = status.Text;
        icon.Icon = state.Healthy ? ready : state.CanStart ? absent : attention;
    }

    async Task Refresh()
    {
        if (checking || changing || closing) return;
        checking = true;
        try
        {
            var state = await gateway.Probe(lifetime.Token);
            if (!closing && !changing) Apply(state);
        }
        catch (OperationCanceledException) { }
        finally { checking = false; }
    }

    async Task Change(GatewayCommand command)
    {
        if (changing || closing || exiting) return;
        changing = true;
        overview?.UpdateControls(null);
        start.Enabled = stop.Enabled = restart.Enabled = false;
        status.Text = "Шлюз: выполняется команда…";
        icon.Text = status.Text;
        icon.Icon = attention;
        try { await gateway.Change(command, lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Gateway command failed ({ex.GetType().Name}).");
            if (!closing) MessageBox.Show("Команда не выполнена. Проверьте конфигурацию, журнал и порт шлюза.",
                "Telegram-шлюз", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            changing = false;
            await Refresh();
            if (!closing && overview is { IsDisposed: false }) await overview.RefreshStatus();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !closing)
        {
            closing = true;
            lifetime.Cancel();
            timer.Dispose();
            overview?.Dispose();
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            ready.Dispose();
            absent.Dispose();
            attention.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
