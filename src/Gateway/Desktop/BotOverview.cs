using System.Text.Json;

namespace GatewayTray;

internal sealed class BotOverview : Form
{
    readonly GatewayStatus gateway;
    readonly Icon? applicationIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
    readonly HistoryPanel history;
    readonly Button start = new() { Text = "Запустить", AutoSize = true, Enabled = false };
    readonly Button stop = new() { Text = "Остановить", AutoSize = true, Enabled = false };
    readonly Button restart = new() { Text = "Перезапустить", AutoSize = true, Enabled = false };
    readonly Label summary = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    readonly Label help = new()
    {
        Dock = DockStyle.Fill,
        Text = "Входящие Telegram → шлюз → указанный маршрут. Ping проверяет локальный API каждого бота, " +
            "но не доставку в Telegram, Slack или Webhook.",
        TextAlign = ContentAlignment.MiddleLeft
    };
    readonly ListView bots = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
    readonly Label metrics = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    readonly Button refresh = new() { Text = "Обновить", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly CancellationTokenSource lifetime = new();
    bool disposingOverview;

    internal BotOverview(GatewayStatus gateway, Func<GatewayCommand, Task> change)
    {
        this.gateway = gateway;
        history = new HistoryPanel(gateway.HistoryDatabase);
        Text = "Telegram Gateway";
        Icon = applicationIcon;
        BackColor = Color.FromArgb(245, 248, 252);
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1020, 560);
        MinimumSize = new Size(625, 355);
        AutoScaleMode = AutoScaleMode.Dpi;

        bots.Columns.Add("Бот", 115);
        bots.Columns.Add("Telegram", 245);
        bots.Columns.Add("Маршрут", 135);
        bots.Columns.Add("Проверка API", 180);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.Controls.Add(summary, 0, 0);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        foreach (var button in new[] { start, stop, restart, refresh })
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Color.FromArgb(207, 220, 238);
            button.BackColor = Color.White;
            button.Padding = new Padding(6, 2, 6, 2);
            actions.Controls.Add(button);
        }
        start.Click += async (_, _) => await change(GatewayCommand.Start);
        stop.Click += async (_, _) => await change(GatewayCommand.Stop);
        restart.Click += async (_, _) => await change(GatewayCommand.Restart);
        layout.Controls.Add(actions, 0, 1);
        layout.Controls.Add(bots, 0, 2);
        layout.Controls.Add(metrics, 0, 3);
        layout.Controls.Add(help, 0, 4);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var online = new TabPage("Обзор");
        var journal = new TabPage("История");
        online.Controls.Add(layout);
        journal.Controls.Add(history);
        tabs.TabPages.AddRange([online, journal]);
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (tabs.SelectedTab == journal) await history.ShowHistory();
        };
        Controls.Add(tabs);

        Shown += async (_, _) => await RefreshStatus();
        refresh.Click += async (_, _) => await RefreshStatus();
    }

    internal void UpdateControls(GatewaySnapshot? snapshot)
    {
        start.Enabled = snapshot?.CanStart ?? false;
        stop.Enabled = restart.Enabled = snapshot?.CanStop ?? false;
        summary.ForeColor = snapshot?.Healthy == true ? Color.FromArgb(19, 110, 75) : Color.FromArgb(40, 63, 94);
        if (snapshot is not null) summary.Text = $"Шлюз: {snapshot.Label}";
    }

    internal async Task RefreshStatus()
    {
        if (IsDisposed || !refresh.Enabled) return;
        refresh.Enabled = false;
        summary.Text = "Проверяю шлюз и ботов…";
        metrics.Text = "";
        try
        {
            var state = await gateway.Probe(lifetime.Token);
            var routes = gateway.ReadRoutes();
            var statuses = state.Healthy
                ? await Task.WhenAll(routes.Select(bot => gateway.Ping(bot, lifetime.Token)))
                : routes.Select(_ => "Шлюз недоступен").ToArray();
            if (IsDisposed) return;

            history.SetBots(routes.Select(x => x.Id));
            bots.BeginUpdate();
            try
            {
                bots.Items.Clear();
                for (int i = 0; i < routes.Count; i++)
                {
                    var route = routes[i];
                    bots.Items.Add(new ListViewItem([route.Id, "@" + route.Username,
                        string.IsNullOrEmpty(route.Route) ? "Не задан" : route.Route, statuses[i]]));
                }
            }
            finally { bots.EndUpdate(); }
            summary.Text = $"Шлюз: {state.Label}. Ботов в конфигурации: {routes.Count}. Проверено в {DateTime.Now:HH:mm:ss}.";
            metrics.Text = state.Metrics;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!IsDisposed) summary.Text = "Не удалось прочитать список ботов из конфигурации шлюза.";
        }
        finally { if (!IsDisposed) refresh.Enabled = true; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposingOverview)
        {
            disposingOverview = true;
            lifetime.Cancel();
            lifetime.Dispose();
            applicationIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
