using System.Runtime.InteropServices;

namespace GatewayTray;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length is < 2 or > 3 || !int.TryParse(args[0], out var port) ||
            port is < 1024 or > 65535 || !Path.IsPathFullyQualified(args[1]) ||
            (args.Length == 3 && args[2] != "--overview"))
            return;

        ApplicationConfiguration.Initialize();
        using var gateway = new GatewayStatus(port, args[1]);
        if (args.Length == 3)
        {
            using var overview = new BotOverview(gateway);
            Application.Run(overview);
            return;
        }

        using var mutex = new Mutex(true, $"Local\\TelegramAgentGateway.DotNet.Tray.{port}", out var first);
        if (!first) return;
        using var tray = new GatewayStatusTray(gateway);
        Application.Run(tray);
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

    public GatewayStatusTray(GatewayStatus gateway)
    {
        this.gateway = gateway;
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.AddRange([start, stop, restart]);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Обзор ботов", null, (_, _) => ShowOverview());
        menu.Items.Add("Обновить статус", null, async (_, _) => await Refresh());
        menu.Items.Add("Выйти из трея", null, (_, _) => ExitThread());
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

    void ShowOverview()
    {
        if (overview is { IsDisposed: false })
        {
            if (overview.WindowState == FormWindowState.Minimized)
                overview.WindowState = FormWindowState.Normal;
            overview.Activate();
            return;
        }

        overview = new BotOverview(gateway);
        overview.Show();
        overview.Activate();
    }

    void Apply(GatewaySnapshot state)
    {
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
        if (changing || closing) return;
        changing = true;
        start.Enabled = stop.Enabled = restart.Enabled = false;
        status.Text = "Шлюз: выполняется команда…";
        icon.Text = status.Text;
        icon.Icon = attention;
        try { await gateway.Change(command, lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException ex)
        {
            if (!closing) MessageBox.Show(ex.Message, "Telegram-шлюз", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (COMException)
        {
            if (!closing) MessageBox.Show("Планировщик Windows не выполнил команду. Проверьте права на задачу шлюза.",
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
