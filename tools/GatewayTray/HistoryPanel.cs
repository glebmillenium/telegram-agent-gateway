using Microsoft.Data.Sqlite;

namespace GatewayTray;

internal sealed class HistoryPanel : UserControl
{
    readonly ComboBox bots = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    readonly ComboBox directions = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 125 };
    readonly CheckBox errors = new() { Text = "Только ошибки", AutoSize = true, Padding = new(0, 5, 0, 0) };
    readonly Button refresh = new() { Text = "Обновить", AutoSize = true };
    readonly Button newer = new() { Text = "Новее", AutoSize = true, Enabled = false };
    readonly Button older = new() { Text = "Старее", AutoSize = true, Enabled = false };
    readonly Label state = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    readonly ListView rows = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true, MultiSelect = false };
    readonly TextBox details = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    readonly string path;
    int page;
    int revision;
    bool started;
    bool updating;

    internal HistoryPanel(string path)
    {
        this.path = path;
        Dock = DockStyle.Fill;
        bots.Items.Add("Все боты");
        bots.SelectedIndex = 0;
        directions.Items.AddRange(["Все сообщения", "Входящие", "Исходящие"]);
        directions.SelectedIndex = 0;
        foreach (var (title,width) in new (string,int)[] {
            ("Время",120),("Направление",92),("Бот",78),("От кого",95),("Кому",95),
            ("Чат / тема",145),("Доставка",190),("Сообщение",260)
        }) rows.Columns.Add(title,width);
        var filters = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        filters.Controls.AddRange([bots, directions, errors, refresh, newer, older]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new(8) };
        layout.RowStyles.Add(new(SizeType.Absolute, 36));
        layout.RowStyles.Add(new(SizeType.Absolute, 25));
        layout.RowStyles.Add(new(SizeType.Percent, 68));
        layout.RowStyles.Add(new(SizeType.Percent, 32));
        layout.Controls.Add(filters,0,0);
        layout.Controls.Add(state,0,1);
        layout.Controls.Add(rows,0,2);
        layout.Controls.Add(details,0,3);
        Controls.Add(layout);
        refresh.Click += async (_,_) => await LoadPage(0);
        newer.Click += async (_,_) => await LoadPage(page-1);
        older.Click += async (_,_) => await LoadPage(page+1);
        bots.SelectedIndexChanged += async (_,_) => { if (!updating) await LoadPage(0); };
        directions.SelectedIndexChanged += async (_,_) => await LoadPage(0);
        errors.CheckedChanged += async (_,_) => await LoadPage(0);
        rows.SelectedIndexChanged += (_,_) =>
        {
            details.Text = rows.SelectedItems.Count == 1 && rows.SelectedItems[0].Tag is HistoryRow item
                ? $"{item.From} → {item.To}   |   {FormatState(item.State)}\r\n" +
                    $"ID сообщения: {item.MessageId?.ToString() ?? "—"}   |   Ответ на: {item.ReplyToId?.ToString() ?? "—"}   |   Попыток: {item.Attempts?.ToString() ?? "—"}\r\n\r\n" +
                    KindBadge(item.Kind) + item.Text + (item.Attachments.Length == 0 ? "" : "\r\n\r\nВложения:\r\n" + item.Attachments)
                : "";
        };
    }

    static string FormatState(string value) => string.Join("; ", value.Split("; ").Select(part =>
    {
        int routeEnd = part.IndexOf(": ", StringComparison.Ordinal);
        string prefix = routeEnd < 0 ? "" : part[..(routeEnd+2)];
        string status = routeEnd < 0 ? part : part[(routeEnd+2)..];
        int errorAt = status.IndexOf(" (", StringComparison.Ordinal);
        string suffix = errorAt < 0 ? "" : ": " + FormatReason(status[(errorAt + 2)..].TrimEnd(')'));
        if (errorAt >= 0) status = status[..errorAt];
        return prefix + (status switch {
            "accepted" => "принято шлюзом, без маршрута", "delivered" => "передано боту",
            "sent" => "отправлено в Telegram", "queued" => "в очереди",
            "delivering" => "передаётся боту", "sending" => "отправляется",
            "failed" or "rejected" or "attention" => "Ошибка", "unknown" => "Не подтверждено",
            "revoked" => "Отменено", _ => status
        }) + suffix;
    }));

    static string FormatReason(string code) => code switch
    {
        "telegram_reply_parent_missing" => "исходное сообщение удалено или недоступно для ответа",
        "telegram_preflight_unavailable" => "Telegram недоступен до отправки",
        "telegram_send_rejected" => "Telegram отклонил отправку",
        "telegram_preflight_failed" => "не удалось проверить доступ к Telegram",
        "telegram_unconfirmed" => "нет квитанции Telegram; повтор не выполнялся",
        "telegram_400" => "Telegram отклонил сообщение (400)",
        "telegram_403" => "Telegram запретил отправку (403)",
        "telegram_429" => "Telegram ограничил частоту отправок (429)",
        "policy_changed" => "настройки маршрута изменились",
        "interrupted" => "работа шлюза была прервана до подтверждения",
        "webhook_dns_unavailable" => "не удалось найти адрес вебхука",
        "webhook_connect_unavailable" => "не удалось соединиться с вебхуком",
        "webhook_rate_limited" => "вебхук ограничил частоту запросов (429)",
        "webhook_unexpected_ack" => "вебхук вернул неожиданный статус подтверждения",
        "webhook_transport_unconfirmed" => "от вебхука нет подтверждения приёма",
        "slack_read_pending" or "slack_readback_mismatch" => "не удалось подтвердить опубликованное сообщение в Slack",
        _ => code
    };

    static string KindBadge(string kind) => kind switch
    {
        "telegram.message.edited" => "[Правка] ",
        "telegram.message.reaction" => "[Реакция] ",
        "telegram.message.reaction_count" => "[Реакции] ",
        _ => ""
    };

    internal void SetBots(IEnumerable<string> ids)
    {
        var current = bots.SelectedItem as string;
        updating = true;
        try
        {
            bots.Items.Clear();
            bots.Items.Add("Все боты");
            foreach (var id in ids) bots.Items.Add(id);
            bots.SelectedIndex = Math.Max(0, current is null ? 0 : bots.Items.IndexOf(current));
        }
        finally { updating = false; }
    }

    internal async Task ShowHistory()
    {
        if (!started) started = true;
        await LoadPage(page);
    }

    internal async Task LoadPage(int target)
    {
        if (!started || target < 0 || IsDisposed) return;
        int request = ++revision;
        string bot = bots.SelectedIndex > 0 ? (string)bots.SelectedItem! : "";
        string dir = directions.SelectedIndex switch { 1 => "in", 2 => "out", _ => "" };
        bool errorsOnly = errors.Checked;
        state.Text = "Читаю историю…";
        newer.Enabled = older.Enabled = false;
        rows.Items.Clear();
        details.Clear();
        try
        {
            if (!File.Exists(path))
            {
                state.Text = "Файл истории шлюза не найден.";
                return;
            }
            var result = await Task.Run(() => MessageHistory.Read(path,bot,dir,errorsOnly,target,CancellationToken.None));
            if (IsDisposed || request != revision) return;
            rows.BeginUpdate();
            try
            {
                foreach (var item in result.Take(MessageHistory.PageSize))
                {
                    var prev = KindBadge(item.Kind) + item.Text.Replace('\r',' ').Replace('\n',' ');
                    if (prev.Length > 160) prev = prev[..160] + "…";
                    rows.Items.Add(new ListViewItem([
                        DateTimeOffset.FromUnixTimeSeconds(item.At).ToLocalTime().ToString("dd.MM HH:mm:ss"),
                        item.Direction == "in" ? "Входящее" : "Исходящее", item.Bot, item.From, item.To,
                        $"{item.Chat} / {item.Topic?.ToString() ?? "General"}", FormatState(item.State), prev
                    ]) { Tag = item, ForeColor = item.Attention switch
                        { "error" => Color.Firebrick, "unknown" => Color.DarkGoldenrod, _ => rows.ForeColor } });
                }
            }
            finally { rows.EndUpdate(); }
            page = target;
            newer.Enabled = page > 0;
            older.Enabled = result.Count > MessageHistory.PageSize;
            state.Text = rows.Items.Count == 0 ? (errorsOnly ? "За последние 30 дней ошибок нет." : "За последние 30 дней записей нет.")
                : $"Последние 30 дней · страница {page+1} · записей {rows.Items.Count}";
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            if (!IsDisposed && request == revision)
                state.Text = "Не удалось открыть журнал шлюза. Нажми «Обновить».";
        }
    }
}
