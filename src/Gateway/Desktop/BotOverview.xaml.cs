using Microsoft.Data.Sqlite;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace GatewayTray;

internal partial class BotOverview : Window
{
    readonly GatewayStatus gateway;
    readonly CancellationTokenSource lifetime = new();
    int page, revision;
    bool started, updating, closed, checking;

    record BotView(string Id, string Username, string Route, string Api);
    record JournalView(HistoryRow Source, string Time, string Direction, string ChatTopic, string State, string Preview);

    internal BotOverview(GatewayStatus gateway, Func<GatewayCommand, Task> change)
    {
        this.gateway = gateway;
        InitializeComponent();
        BotFilter.Items.Add("Все боты");
        BotFilter.SelectedIndex = 0;
        DirectionFilter.ItemsSource = new[] { "Все события", "Входящие", "Исходящие", "ID через Slack", "Чтение ботом" };
        DirectionFilter.SelectedIndex = 0;
        StartButton.Click += async (_, _) => await change(GatewayCommand.Start);
        StopButton.Click += async (_, _) => await change(GatewayCommand.Stop);
        RestartButton.Click += async (_, _) => await change(GatewayCommand.Restart);
        RefreshButton.Click += async (_, _) => await RefreshStatus();
        Loaded += async (_, _) => await RefreshStatus();
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        };
        Tabs.SelectionChanged += async (_, e) =>
        {
            if (!ReferenceEquals(e.Source, Tabs)) return;
            if (ReferenceEquals(Tabs.SelectedItem, GroupTab)) LoadGroups();
            if (ReferenceEquals(Tabs.SelectedItem, ProfileTab)) await RefreshProfiles();
            if (ReferenceEquals(Tabs.SelectedItem, JournalTab))
            {
                started = true;
                await LoadPage(page);
            }
        };
        GroupTree.SelectedItemChanged += (_, _) => ShowMembers();
        GroupRefresh.Click += async (_, _) => await RefreshMembers();
        ProfileRefresh.Click += async (_, _) => await RefreshProfiles();
        ProfileGrid.SelectionChanged += (_, _) => ShowProfile(ProfileGrid.SelectedItem as BotProfile);
        BotFilter.SelectionChanged += async (_, _) => { if (!updating) await LoadPage(0); };
        DirectionFilter.SelectionChanged += async (_, _) => await LoadPage(0);
        ErrorsOnly.Checked += async (_, _) => await LoadPage(0);
        ErrorsOnly.Unchecked += async (_, _) => await LoadPage(0);
        JournalRefresh.Click += async (_, _) => await LoadPage(0);
        Newer.Click += async (_, _) => await LoadPage(page-1);
        Older.Click += async (_, _) => await LoadPage(page+1);
        HistoryGrid.SelectionChanged += (_, _) =>
        {
            if (HistoryGrid.SelectedItem is not JournalView view) { Details.Clear(); return; }
            var item = view.Source;
            Details.Text = $"{item.From} → {item.To}   |   {view.State}\r\n" +
                $"ID сообщения: {item.MessageId?.ToString() ?? "—"}   |   Ответ на: {item.ReplyToId?.ToString() ?? "—"}   |   Попыток: {item.Attempts?.ToString() ?? "—"}\r\n\r\n" +
                (item.EventId is { } id ? $"ID события: {id}\r\n\r\n" : "") + KindBadge(item.Kind) + item.Text + (item.Attachments.Length == 0 ? "" : "\r\n\r\nВложения:\r\n" + item.Attachments);
        };
    }

    void ShowProfile(BotProfile? profile)
    {
        if (profile is null) { ProfileDetails.Clear(); return; }
        var skills = profile.SkillRefs.Length > 0 ? "\n• " + string.Join("\n• ", profile.SkillRefs) : " — не указаны";
        ProfileDetails.Text = $"{profile.Id}\n\nРоль: {profile.Role}\nТон: {profile.Tone}\n\nСсылки на навыки:{skills}" +
            (string.IsNullOrWhiteSpace(profile.Source) ? "" : $"\n\nИсточник: {profile.Source}");
    }

    async Task RefreshProfiles()
    {
        if (closed || !ProfileRefresh.IsEnabled) return;
        ProfileRefresh.IsEnabled = false;
        var selected = (ProfileGrid.SelectedItem as BotProfile)?.Id;
        ProfileGrid.ItemsSource = null;
        ProfileDetails.Clear();
        ProfileState.Text = "Читаю каталог…";
        try
        {
            if (gateway.ProfileCatalogFile is not { } path)
            {
                ProfileState.Text = "Каталог не подключён. Укажи profileCatalogFile в конфигурации шлюза.";
                return;
            }
            var catalog = await ProfileCatalog.ReadAsync(path, lifetime.Token);
            if (closed) return;
            var status = catalog.Status == "draft" ? "черновик" : catalog.Status;
            ProfileState.Text = $"Версия {catalog.Version} · {status} · Профилей: {catalog.Profiles.Length} · Только просмотр";
            ProfileGrid.ItemsSource = catalog.Profiles;
            if (catalog.Profiles.Length > 0)
                ProfileGrid.SelectedItem = catalog.Profiles.FirstOrDefault(x => x.Id == selected) ?? catalog.Profiles[0];
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!closed) ProfileState.Text = "Файл каталога не найден. Проверь profileCatalogFile и нажми «Обновить».";
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
        {
            if (!closed) ProfileState.Text = "Неверный формат каталога. Проверь JSON и версию схемы.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!closed) ProfileState.Text = "Не удалось открыть каталог. Проверь доступ к файлу.";
        }
        finally { if (!closed) ProfileRefresh.IsEnabled = true; }
    }

    internal void UpdateControls(GatewaySnapshot? snapshot)
    {
        StartButton.IsEnabled = snapshot?.CanStart ?? false;
        StopButton.IsEnabled = RestartButton.IsEnabled = snapshot?.CanStop ?? false;
        if (ReferenceEquals(Tabs.SelectedItem, GroupTab))
        {
            if (snapshot is null) GroupPanel.IsEnabled = false;
            else if (!GroupPanel.IsEnabled && snapshot.Running || !snapshot.Running && GroupTree.Items.Count != 0)
                LoadGroups();
        }
        GatewayState.Text = snapshot?.Label ?? "Выполняется команда";
        StatusDot.Fill = new SolidColorBrush(snapshot is null ? Color.FromRgb(248, 202, 116) :
            snapshot.Healthy ? Color.FromRgb(84, 226, 164) :
            snapshot.Running ? Color.FromRgb(248, 202, 116) : Color.FromRgb(251, 143, 156));
    }

    internal async Task RefreshStatus()
    {
        if (closed || checking) return;
        checking = true;
        RefreshButton.IsEnabled = false;
        Summary.Text = "Проверяю локальный API…";
        try
        {
            var state = await gateway.Probe(lifetime.Token);
            var routes = gateway.ReadRoutes();
            var statuses = state.Healthy
                ? await Task.WhenAll(routes.Select(bot => gateway.Ping(bot, lifetime.Token)))
                : routes.Select(_ => "Шлюз недоступен").ToArray();
            if (closed) return;
            BotGrid.ItemsSource = routes.Select((route, i) => new BotView(route.Id, "@" + route.Username,
                string.IsNullOrEmpty(route.Route) ? "Не задан" : route.Route, statuses[i])).ToArray();
            var previous = BotFilter.SelectedItem as string;
            updating = true;
            try
            {
                BotFilter.Items.Clear();
                BotFilter.Items.Add("Все боты");
                foreach (var route in routes) BotFilter.Items.Add(route.Id);
                BotFilter.SelectedIndex = Math.Max(0, previous is null ? 0 : BotFilter.Items.IndexOf(previous));
            }
            finally { updating = false; }
            Summary.Text = $"В конфигурации: {routes.Count} · Проверено в {DateTime.Now:HH:mm:ss} · Ping проверяет локальный API, не доставку.";
            Metrics.Text = state.Metrics;
        }
        catch (OperationCanceledException) { }
        finally
        {
            checking = false;
            if (!closed) RefreshButton.IsEnabled = true;
        }
    }

    async Task LoadPage(int target)
    {
        if (!started || target < 0 || closed) return;
        var request = ++revision;
        var bot = BotFilter.SelectedIndex > 0 ? (string)BotFilter.SelectedItem! : "";
        var direction = DirectionFilter.SelectedIndex switch { 1 => "in", 2 => "out", 3 => "ref", 4 => "read", _ => "" };
        var errors = ErrorsOnly.IsChecked == true;
        JournalState.Text = "Читаю историю…";
        Newer.IsEnabled = Older.IsEnabled = false;
        HistoryGrid.ItemsSource = null;
        Details.Clear();
        var token = lifetime.Token;
        try
        {
            if (!File.Exists(gateway.HistoryDatabase))
            {
                JournalState.Text = "Файл истории шлюза не найден.";
                return;
            }
            var rows = await Task.Run(() => MessageHistory.Read(gateway.HistoryDatabase, bot, direction, errors, target, token), token);
            if (closed || request != revision) return;
            var shown = rows.Take(MessageHistory.PageSize).Select(item =>
            {
                var preview = KindBadge(item.Kind) + item.Text.Replace('\r', ' ').Replace('\n', ' ');
                return new JournalView(item, DateTimeOffset.FromUnixTimeMilliseconds(item.At).ToLocalTime().ToString(item.Direction == "read" ? "dd.MM HH:mm:ss.fff" : "dd.MM HH:mm:ss"),
                    item.Direction switch { "in" => "Входящее", "ref" => "ID через Slack", "read" => "Чтение ботом", _ => "Исходящее" }, $"{item.Chat} / {item.Topic?.ToString() ?? "General"}",
                    FormatState(item.State), preview.Length > 160 ? preview[..160] + "…" : preview);
            }).ToArray();
            HistoryGrid.ItemsSource = shown;
            page = target;
            Newer.IsEnabled = page > 0;
            Older.IsEnabled = rows.Count > MessageHistory.PageSize;
            JournalState.Text = shown.Length == 0
                ? errors ? "За последние 30 дней ошибок нет." : "За последние 30 дней записей нет."
                : $"Последние 30 дней · Страница {page + 1} · Записей {shown.Length}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            if (!closed && request == revision) JournalState.Text = "Не удалось открыть журнал. Нажми «Обновить».";
        }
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
            "slack_reference_sent" => "Slack получил ID",
            "event_body_served" => "Шлюз выдал текст боту",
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
        "telegram.message.pinned" => "[Закрепление] ",
        "telegram.message.reaction" => "[Реакция] ",
        "telegram.message.reaction_count" => "[Реакции] ",
        _ => ""
    };

}
